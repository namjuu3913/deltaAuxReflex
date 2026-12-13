"""OpenDecider-small (Qwen3-4B-Instruct-2507 + LoRA) for the flight server, in FP8 on one GPU.

Why not opendecider.load(): SmallModel puts the whole bf16 model (~8 GB) on the GPU, which does not fit the
RTX 5060 (8 GB), and it runs one question per forward pass. Here:

  1. base + LoRA are merged on the CPU in bf16 (same weights the package would build),
  2. every Linear of the decoder layers becomes Fp8Linear: e4m3 weights with one scale per output channel,
     activations quantised per tensor on the fly (dynamic amax) -> torch._scaled_mm on the FP8 tensor cores
     (Ada sm_89 / Blackwell sm_120). sm_120 with this torch build supports only tensor-wise scales in _scaled_mm,
     so the per-channel weight scale is applied to the bf16 output instead (one cheap multiply),
  3. lm_head is cut to the 26 option-letter rows (the answer is read from those logits only),
  4. embeddings, norms and everything else stay bf16.

Weights on the GPU: ~3.6 GB FP8 + ~0.8 GB bf16 embeddings.

The prompt is opendecider's own (prompt.render + prompt.chat_ids), so the answers are the trained ones; the only
difference to the reference PyTorch path is the FP8 rounding (checked by compare_fp8.py).
"""
from __future__ import annotations

import torch
import torch.nn as nn

FP8 = torch.float8_e4m3fn
FP8_MAX = 448.0
# activations: scale to a little under FP8_MAX, so bf16 rounding of x / scale can never overflow e4m3 (448 -> NaN)
ACT_TARGET = 432.0


class QuantShare:
    """Linears fed the very same input tensor (q/k/v, gate/up) quantise it once: the first one called stores
    (x, xq, xs), the others reuse it when they get the same tensor object. Python-level, so CUDA-Graph safe."""
    __slots__ = ("x", "xq", "xs")

    def __init__(self):
        self.x = self.xq = self.xs = None


def quantize_act(x2: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
    """per-tensor dynamic scale: one reduction (inf-norm = amax |x|), stays on the GPU (no sync, graph-safe)"""
    xs = torch.linalg.vector_norm(x2, float("inf")).float().clamp(min=1e-12) / ACT_TARGET
    return (x2 / xs).to(FP8), xs


class Fp8Linear(nn.Module):
    """y = x @ W^T (+ b) with W in e4m3 and x quantised per tensor at run time.

    weight_scale "tensor": one scale for W, folded into _scaled_mm (no extra pass over the output).
    weight_scale "channel": one scale per output row, applied to the bf16 output (sm_120 has no row-wise _scaled_mm)."""

    def __init__(self, lin: nn.Linear, weight_scale: str = "tensor", share: QuantShare | None = None):
        super().__init__()
        w = lin.weight.detach().float()
        if weight_scale == "channel":
            s = w.abs().amax(dim=1, keepdim=True).clamp(min=1e-12) / FP8_MAX
            self.register_buffer("ws", s.squeeze(1).to(torch.bfloat16), persistent=False)       # (N,)
            self.register_buffer("wscalar", torch.ones((), dtype=torch.float32), persistent=False)
        elif weight_scale == "tensor":
            s = w.abs().amax().clamp(min=1e-12) / FP8_MAX
            self.ws = None
            self.register_buffer("wscalar", s.reshape(()).float(), persistent=False)
        else:
            raise ValueError(f"weight_scale {weight_scale!r}: tensor or channel")
        self.register_buffer("wq", (w / s).to(FP8), persistent=False)                       # (N, K) row-major
        self.bias = None if lin.bias is None else nn.Parameter(lin.bias.detach().to(torch.bfloat16), requires_grad=False)
        self.in_features, self.out_features = lin.in_features, lin.out_features
        self.share = share

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        shape = x.shape
        sh = self.share
        if sh is not None and sh.x is x:
            xq, xs = sh.xq, sh.xs
        else:
            xq, xs = quantize_act(x.reshape(-1, shape[-1]))
            if sh is not None:
                sh.x, sh.xq, sh.xs = x, xq, xs
        y = torch._scaled_mm(xq, self.wq.t(), scale_a=xs, scale_b=self.wscalar, out_dtype=torch.bfloat16)
        if self.ws is not None:
            y = y * self.ws
        if self.bias is not None:
            y = y + self.bias
        return y.reshape(*shape[:-1], self.out_features)


SHARED_INPUT = (("q_proj", "k_proj", "v_proj"), ("gate_proj", "up_proj"))


def quantize_decoder(model: nn.Module, weight_scale: str = "tensor", device: str | None = None) -> int:
    """Replace every nn.Linear inside the decoder layers by Fp8Linear (in place). Returns how many.
    With `device`, each layer is moved there first and quantised there (one bf16 layer at a time on the GPU: fast
    even when the server is pinned to a few CPU cores)."""
    n = 0
    for layer in model.model.layers:
        if device is not None:
            layer.to(device)
        for parent in layer.modules():
            shares = {}
            for group in SHARED_INPUT:
                if all(isinstance(getattr(parent, g, None), nn.Linear) for g in group):
                    s = QuantShare()
                    shares.update({g: s for g in group})
            for name, child in list(parent.named_children()):
                if isinstance(child, nn.Linear):
                    setattr(parent, name, Fp8Linear(child, weight_scale, shares.get(name)))
                    n += 1
    return n


class SmallFp8:
    """Loaded model: tokenizer, decoder (model.model) on the GPU, and the letter rows of lm_head."""

    def __init__(self, adapter: str = "manjunathshiva/opendecider-small", device: str = "cuda",
                 quant: str = "fp8", weight_scale: str = "tensor"):
        import json
        from pathlib import Path

        from huggingface_hub import snapshot_download
        from peft import PeftModel
        from transformers import AutoModelForCausalLM, AutoTokenizer

        from opendecider.prompt import LETTERS

        path = Path(adapter)
        if not (path / "opendecider.json").exists():
            path = Path(snapshot_download(adapter))
        meta = json.loads((path / "opendecider.json").read_text())
        if meta.get("kind") != "small":
            raise SystemExit(f"{adapter}: kind {meta.get('kind')!r}, this backend is for opendecider-small (LoRA on Qwen3)")
        base = meta["base_model"]
        self.name, self.base, self.quant, self.device = adapter, base, quant, device
        self.weight_scale = weight_scale if quant == "fp8" else "-"

        self.tok = AutoTokenizer.from_pretrained(base)
        m = AutoModelForCausalLM.from_pretrained(base, dtype=torch.bfloat16)                 # CPU
        m = PeftModel.from_pretrained(m, str(path)).merge_and_unload().eval()
        self.letters = [self.tok.encode(c, add_special_tokens=False)[0] for c in LETTERS]
        # only the option letters' logits are ever read
        w_letters = m.lm_head.weight.detach()[self.letters].float().clone()   # fp32: see letter_logits
        if quant == "fp8":
            self.n_fp8 = quantize_decoder(m, weight_scale, device)
        elif quant == "bf16":
            self.n_fp8 = 0
        else:
            raise ValueError(f"quant {quant!r}: fp8 or bf16")
        dec = m.model
        del m   # drops lm_head (tied to the embeddings: the tensor lives on in dec.embed_tokens)
        self.dec = dec.to(device).eval()
        self.w_letters = w_letters.to(device)
        self.max_input_tokens = int(getattr(self.dec.config, "max_position_embeddings", 32768))
        self.hidden = int(self.dec.config.hidden_size)

    def vram_gb(self) -> float:
        b = sum(t.numel() * t.element_size() for t in list(self.dec.parameters()) + list(self.dec.buffers()))
        return (b + self.w_letters.numel() * 4) / 2**30

    def forward_hidden(self, x: torch.Tensor) -> torch.Tensor:
        """x: (B, L) right-padded ids. No attention mask: with a causal mask, padding after a row's last real token
        cannot change it, so every row is read at its own last position (as SmallModel._letters_batch)."""
        return self.dec(input_ids=x, use_cache=False).last_hidden_state

    def letter_logits(self, h_last: torch.Tensor) -> torch.Tensor:
        """(B, hidden) -> (B, 26) in fp32. The reference path computes these in bf16, which rounds a logit near 20
        to steps of 0.125 (probabilities move in ~0.015-0.03 steps); fp32 costs nothing for 26 rows."""
        return h_last.float() @ self.w_letters.t()
