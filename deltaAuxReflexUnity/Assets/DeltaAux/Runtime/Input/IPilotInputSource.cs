using System;

namespace DeltaAux.Input
{
    /// <summary>입력 장치 하나 (키보드·마우스 / HOTAS / VR 컨트롤러).</summary>
    public interface IPilotInputSource : IDisposable
    {
        string Name { get; }

        /// <summary>장치가 지금 연결돼 있는가.</summary>
        bool IsConnected { get; }

        void Enable();
        void Disable();

        /// <summary>이번 프레임 입력을 cmd에 채운다 (cmd는 비어 있는 상태로 넘어옴).</summary>
        void Read(ref PilotCommand cmd, float dt);
    }
}
