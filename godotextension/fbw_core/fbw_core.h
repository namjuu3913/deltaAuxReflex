// fbw_core.h — 6DoF Fly-by-wire controller, Layer 1 (engine independent)
//
// 이 파일과 fbw_core.cpp는 Godot에 의존하지 않는 순수 C++17이다.
// 같은 코드를 Godot(GDExtension), 다른 엔진, HIL 보드에서 그대로 컴파일할 수 있게:
//   - 표준 라이브러리 <cmath>만 사용, 동적 할당 없음, float32, 고정 주기 step()
//   - 좌표계는 "기체 좌표계(body frame)" 하나만 사용. 엔진 좌표계 변환은 바깥 어댑터가 한다.
//
// 기체 좌표계 (Godot과 같음, 오른손 좌표계)
//   +X = 오른쪽 날개, +Y = 위, -Z = 기수 방향
//   회전 성분: x = 피치(+ 기수 올림), y = 요(+ 좌회전), z = 롤(+ 좌측 롤)
//
// 제어 구조 (조종사의 기동 판단에는 개입하지 않음: 스틱 명령을 안정적으로 실행만 함)
//
//   스틱(-1..1) ──▶ 데드존 ──▶ × 최대 회전 속도 ──▶ 1차 명령 필터 ──┐
//                                                                    ├─▶ 목표 회전 속도 ──▶ 회전 속도 루프(PI + 피드포워드)
//   스틱 놓음 ──▶ 회전이 충분히 멈추면 그 자세를 기억 ──▶ 자세 오차 × Kp ──┘                     │
//                                                                                                  ▼
//                                                       토크 = 관성 ⊙ (Kp·e + Ki·∫e + Kff·목표 각가속도), 축별 한계
//
//   - 자세 유지: 스틱을 놓은 뒤 각속도가 hold_engage_rate 아래로 떨어진 순간의 자세를 기억하고 그 자세로 복귀
//     (놓자마자 기억하면 남은 회전 관성 때문에 되돌아가는 느낌이 남 → 먼저 회전을 멈춘 뒤 기억)
//   - 큰 외란(충돌, 순간이동, 리스폰)으로 자세 오차가 recapture_angle을 넘으면 현재 자세를 새로 기억
//     (예전 자세로 억지로 되돌아가는 판단을 하지 않음)
//   - 적분 포화 방지: 토크가 한계에 걸린 축은 그 프레임 적분을 되돌림
//
// 이동 (step6): 추력 명령(-1..1)은 조종사가 정한 그대로 힘으로 변환 (기동 판단에 개입 안 함)
//   + 기본 항력: 모든 축에 F = -m · lin_drag · v   (엔진의 linear_damp를 대체)
//   + 이동 SAS: 명령이 0인 측면(sway)/수직(heave) 축에만 F = -m · sas_lin_gain · ratio · v
//     → 손을 떼면 옆/위아래로 미끄러지던 드리프트가 부드럽게 멈춤. 전진(surge)은 관성 유지.
//
// SAS 강도 (sas_damping_ratio 0..1): 외부(예: Bio-FSM 인지 부하/패닉)에서 실시간 조절
//   - 회전: 손 뗐을 때 회전을 멈추는 강도와 자세 유지 강도에 0.25 + 0.75·ratio 배
//     (ratio 1 = 기본 튜닝 그대로, 0 = 아주 무르게 멈추고 자세 유지 거의 없음)
//   - 이동: 위 이동 SAS 항에 ratio 배
#pragma once

namespace fbw {

struct Vec3 {
    float x = 0.f, y = 0.f, z = 0.f;
};

// 단위 쿼터니언, body → world 회전
struct Quat {
    float x = 0.f, y = 0.f, z = 0.f, w = 1.f;
};

struct Params {
    Vec3 max_rate{3.4f, 3.5f, 4.1f};      // 스틱 최대일 때 목표 회전 속도 (rad/s): 피치, 요, 롤
    Vec3 max_accel{40.f, 35.f, 60.f};     // 축별 최대 각가속도 (rad/s²) → 토크 한계 = 관성 × 이 값
    Vec3 rate_kp{16.f, 16.f, 16.f};       // 회전 속도 루프 비례 (1/s)
    Vec3 rate_ki{20.f, 20.f, 20.f};       // 회전 속도 루프 적분 (1/s²)
    float rate_ff = 1.f;                   // 목표 각가속도 피드포워드 (0~1)
    float attitude_kp = 6.f;               // 자세 유지: 자세 오차(rad) → 목표 회전 속도 (1/s)
    float hold_max_rate = 1.5f;            // 자세 유지 중 복귀 회전 속도 상한 (rad/s)
    float hold_engage_rate = 0.25f;        // 이 각속도(rad/s) 아래로 떨어지면 자세를 기억
    float recapture_angle = 0.6f;          // 자세 오차가 이보다 크면(rad) 현재 자세를 새로 기억
    float stick_deadzone = 0.03f;          // 스틱 데드존 (축별)
    float cmd_tau = 0.04f;                 // 명령 필터 시정수 (s)
    float integrator_limit = 1.0f;         // 적분 상태 한계 (rad)
    float authority = 1.f;                 // 최대 회전 속도 배율 (외부 상태에 따라 조절 가능)

    // ── 이동 (step6) ──
    Vec3 thrust_pos{50.f, 50.f, 50.f};     // +방향 최대 추력 (N): 오른쪽(sway), 위(heave), 전진(surge)
    Vec3 thrust_neg{50.f, 50.f, 50.f};     // -방향 최대 추력 (N): 왼쪽, 아래, 후진
    float lin_drag = 1.5f;                  // 기본 항력 (1/s), 모든 축
    float sas_lin_gain = 4.f;               // 이동 SAS (1/s), 명령 0인 측면/수직 축
    float sas_damping_ratio = 0.8f;         // SAS 강도 0..1 (회전·이동 공통)
};

struct Input {
    float dt = 1.f / 60.f;   // 제어 주기 (s)
    Vec3 stick;              // 조종사 명령 -1..1 (x 피치, y 요, z 롤)
    Vec3 omega_body;         // 측정 각속도, 기체 좌표계 (rad/s)
    Quat attitude;           // 측정 자세 (body → world)
    Vec3 inertia;            // 주관성 모멘트, 기체 좌표계 대각 (kg·m²)
};

// 6축 입력 (step6): 회전 명령은 Input.stick, 이동 명령/속도/질량은 여기
struct Input6 : Input {
    Vec3 translate;          // 이동 명령 -1..1: x sway(+오른쪽), y heave(+위), z surge(+전진)
    Vec3 vel_body;           // 측정 선속도, 기체 좌표계 (m/s) — 전진은 -Z
    float mass = 1.f;        // kg
};

struct Output {
    Vec3 torque_body;        // 가할 토크, 기체 좌표계 (N·m)
    Vec3 force_body;         // 가할 힘, 기체 좌표계 (N) — step6에서만 채움
    Vec3 rate_cmd;           // 이번 주기 목표 회전 속도 (rad/s)
    Vec3 attitude_error;     // 자세 유지 오차, 기체 좌표계 회전 벡터 (rad)
    bool holding = false;    // 자세 유지 중인지
    bool saturated = false;  // 어느 축이든 토크 한계에 걸렸는지
};

class Controller {
public:
    Params params;

    // 상태 초기화 (리스폰/모드 전환 시). attitude를 현재 자세로 기억하고 자세 유지 상태로 시작.
    void reset(const Quat& attitude);
    // 한 주기 계산. 엔진 물리 주기마다 정확히 한 번 호출.
    Output step(const Input& in);
    // 6DoF 한 주기 (회전 + 이동). 엔진 물리 주기마다 정확히 한 번 호출.
    Output step6(const Input6& in);

    bool holding() const { return holding_; }

private:
    Quat hold_att_{};
    bool holding_ = false;
    bool waiting_to_hold_ = false;
    Vec3 integ_{};
    Vec3 cmd_filt_{};
    Vec3 prev_cmd_{};
    bool initialized_ = false;
};

}  // namespace fbw
