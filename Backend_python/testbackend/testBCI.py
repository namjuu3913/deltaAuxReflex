import serial, time

for port in ['COM9', 'COM3']:
    try:
        ser = serial.Serial(port, 115200, timeout=1)
        ser.write(b'b')  # OpenBCI start streaming command
        time.sleep(0.5)
        data = ser.read(64)
        print(f"{port} -> {len(data)} bytes: {data[:20].hex(' ')}")
        ser.close()
    except Exception as e:
        print(f"{port} error: {e}")