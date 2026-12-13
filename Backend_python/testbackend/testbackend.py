import socket
import struct

UDP_IP = "0.0.0.0"
UDP_PORT = 5005

# C++ 구조체와 정확히 일치하는 언패킹 포맷 (Little-endian, 총 64 Bytes)
# I(4) + I(4) + Q(8) + 8f(32) + B(1) + 15s(15) = 64 Bytes
PACKET_FORMAT = "<IIQ8fB15s"

sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
sock.bind((UDP_IP, UDP_PORT))

print(f"Listening for 64-byte EEG packets on port {UDP_PORT}...")

last_seq = -1
dropped = 0

while True:
    data, addr = sock.recvfrom(64)
    if len(data) != 64:
        continue
        
    magic, seq, ts, *channels, hw_state, _ = struct.unpack(PACKET_FORMAT, data)
    
    if last_seq != -1 and seq != last_seq + 1:
        dropped += (seq - last_seq - 1)
    last_seq = seq

    # 1초(250패킷)마다 상태 출력 또는 패닉 버튼 눌렸을 때 출력
    if seq % 250 == 0 or (hw_state & 0x01):
        mode = "🚨 [PANIC - 25Hz Beta]" if (hw_state & 0x01) else "🟢 [CALM - 10Hz Alpha]"
        print(f"Seq: {seq:06d} | Dropped: {dropped} | {mode} | Ch0: {channels[0]:6.2f} uV")