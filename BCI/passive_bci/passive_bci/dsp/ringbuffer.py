"""Fixed-length ring buffer per channel (time + 8 channels)."""
from __future__ import annotations

import threading

import numpy as np


class RingBuffer:
    def __init__(self, capacity: int, n_ch: int):
        self.cap = int(capacity)
        self.n_ch = n_ch
        self.t = np.zeros(self.cap)
        self.x = np.zeros((self.cap, n_ch))
        self.count = 0          # total samples pushed so far
        self._lock = threading.Lock()

    def push(self, t: np.ndarray, x: np.ndarray) -> None:
        n = len(t)
        if n == 0:
            return
        with self._lock:
            if n >= self.cap:
                t, x = t[-self.cap:], x[-self.cap:]
                n = self.cap
            start = self.count % self.cap
            first = min(n, self.cap - start)
            self.t[start:start + first] = t[:first]
            self.x[start:start + first] = x[:first]
            if first < n:
                self.t[:n - first] = t[first:]
                self.x[:n - first] = x[first:]
            self.count += n

    def latest(self, n: int) -> tuple[np.ndarray, np.ndarray]:
        """The most recent n samples (chronological). Fewer if not yet full."""
        with self._lock:
            n = min(n, self.count, self.cap)
            if n == 0:
                return np.zeros(0), np.zeros((0, self.n_ch))
            end = self.count % self.cap
            idx = (np.arange(end - n, end)) % self.cap
            return self.t[idx].copy(), self.x[idx].copy()

    def __len__(self) -> int:
        return min(self.count, self.cap)
