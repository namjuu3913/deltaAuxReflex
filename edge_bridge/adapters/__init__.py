"""Swappable backend adapters for the Edge bridge.

    llm.py       OpenAI-compatible chat + tool calling      make_llm()
    stt.py       HTTP speech-to-text                        make_stt()
    tts.py       WebSocket / HTTP streaming text-to-speech  make_tts()
    decision.py  OpenDecider UDP decision server            make_decision()

Interfaces live in base.py. To use your own server, write a class with the same method(s) and
return it from the factory.
"""

from adapters.decision import make_decision
from adapters.llm import make_llm
from adapters.stt import make_stt
from adapters.tts import make_tts

__all__ = ["make_decision", "make_llm", "make_stt", "make_tts"]
