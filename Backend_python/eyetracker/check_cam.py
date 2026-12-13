import cv2

for idx in range(5):
    cap = cv2.VideoCapture(idx, cv2.CAP_DSHOW)
    if cap.isOpened():
        ret, frame = cap.read()
        if ret and frame is not None:
            print(f"[성공] 카메라 인덱스 {idx}: 해상도 {frame.shape[1]}x{frame.shape[0]}")
        else:
            print(f"[열림/프레임없음] 카메라 인덱스 {idx}")
        cap.release()
    else:
        print(f"[닫힘] 카메라 인덱스 {idx}")