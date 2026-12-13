import cv2

for idx in range(5):
    cap = cv2.VideoCapture(idx, cv2.CAP_DSHOW)
    if cap.isOpened():
        ret, frame = cap.read()
        if ret and frame is not None:
            print(f"[OK] camera index {idx}: resolution {frame.shape[1]}x{frame.shape[0]}")
        else:
            print(f"[opened / no frame] camera index {idx}")
        cap.release()
    else:
        print(f"[closed] camera index {idx}")