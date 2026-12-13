"""서버 테스트 클라이언트: 스키마 확인 → 명령 몇 개 전송 → 숫자/왕복 지연 출력

  python client_test.py                     # 기본 명령 세트
  python client_test.py "break right, missile six o'clock"
  python client_test.py --bench 200         # 왕복 지연 통계
"""
from __future__ import annotations

import json
import socket
import statistics
import struct
import sys
import time

HOST, PORT = "127.0.0.1", 4300
HEADER = struct.Struct("<4sIBBHf")

DEFAULT = [
    "Break left now, missile inbound!",
    "turn right ninety degrees",
    "climb, take it easy",
    "do a barrel roll",
    "full throttle, afterburner",
    "reverse course",
    "level off",
    "engage the target",
    "what's our fuel status?",
]


def call(sock, req: dict):
    sock.sendto(json.dumps(req, ensure_ascii=False).encode("utf-8"), (HOST, PORT))
    data, _ = sock.recvfrom(65535)
    return data


def main() -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(3.0)
    schema = json.loads(call(sock, {"cmd": "schema"}))
    slots = schema["slots"]
    print("slots:", slots)

    args = sys.argv[1:]
    if args and args[0] == "--bench":
        n = int(args[1]) if len(args) > 1 else 200
        rtt, srv = [], []
        for i in range(n):
            t = time.perf_counter()
            data = call(sock, {"id": i, "text": DEFAULT[i % len(DEFAULT)], "state": {"alt_m": 320, "speed_mps": 85}})
            rtt.append((time.perf_counter() - t) * 1000)
            srv.append(HEADER.unpack_from(data)[5])
        rtt.sort(); srv.sort()
        print(f"{n}회  왕복 p50 {statistics.median(rtt):.2f}ms  p95 {rtt[int(n * .95)]:.2f}ms  max {rtt[-1]:.2f}ms"
              f"  | 서버 처리 p50 {statistics.median(srv):.2f}ms  max {srv[-1]:.2f}ms")
        return

    for i, text in enumerate(args or DEFAULT):
        t = time.perf_counter()
        data = call(sock, {"id": i, "text": text, "state": {"alt_m": 320, "speed_mps": 85}})
        rtt = (time.perf_counter() - t) * 1000
        magic, rid, status, _, n, srv_ms = HEADER.unpack_from(data)
        nums = struct.unpack_from(f"<{n}f", data, HEADER.size)
        pairs = "  ".join(f"{s}={v:.2f}" for s, v in zip(slots, nums))
        print(f"[{rid}] status={status} 서버 {srv_ms:5.2f}ms 왕복 {rtt:5.2f}ms | {text}\n      {pairs}")


if __name__ == "__main__":
    main()
