using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 에너지 검 연출 (콕핏 리그의 자식). 판정은 ShipWeapons, 이건 그리기만.
    ///   ReadyPose() 돌진 중 — 검을 옆으로 뺀 자세
    ///   Swing()     베기 — 좌↔우 번갈아 부채꼴로 휘두름
    /// 날은 길쭉한 발광 상자 하나 (외부 에셋 없음). 모양은 새로 디자인할 때 교체.
    /// </summary>
    public sealed class EnergySwordFx : MonoBehaviour
    {
        public Color color = new Color(0.35f, 0.85f, 1f, 0.9f);
        public float swingTime = 0.18f;
        public float fadeTime = 0.16f;
        [Tooltip("손잡이 위치 (리그 로컬)")]
        public Vector3 pivot = new Vector3(0f, -0.45f, 0.1f);
        public float bladeStart = 0.7f;
        public float bladeLength = 2.6f;
        public float bladeWidth = 0.06f;
        public float arcHalfDeg = 72f;
        public float tiltDeg = 22f;

        enum State { Hidden, Ready, Swing, Fade }
        State state = State.Hidden;
        float t, side = 1f;
        Transform hinge;
        MeshRenderer blade;
        MaterialPropertyBlock mpb;
        static readonly int BaseColor = Shader.PropertyToID("_BaseColor");

        void Awake()
        {
            hinge = new GameObject("SwordHinge").transform;
            hinge.SetParent(transform, false);
            hinge.localPosition = pivot;
            var b = new GameObject("Blade");
            b.transform.SetParent(hinge, false);
            b.transform.localPosition = new Vector3(0f, 0f, bladeStart + bladeLength * 0.5f);
            b.transform.localScale = new Vector3(bladeWidth, bladeWidth * 0.3f, bladeLength);
            b.AddComponent<MeshFilter>().sharedMesh = CombatFx.CubeMesh;
            blade = b.AddComponent<MeshRenderer>();
            blade.sharedMaterial = CombatFx.Instance.beamMaterial;
            blade.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mpb = new MaterialPropertyBlock();
            Hide();
        }

        public void Hide()
        {
            state = State.Hidden;
            if (blade != null) blade.enabled = false;
        }

        public void ReadyPose()
        {
            state = State.Ready;
            blade.enabled = true;
            SetAngle(arcHalfDeg * side, 1f);
        }

        public void Swing()
        {
            state = State.Swing;
            t = 0f;
            blade.enabled = true;
        }

        void Update()
        {
            switch (state)
            {
                case State.Swing:
                    t += Time.deltaTime;
                    float k = Mathf.Clamp01(t / swingTime);
                    float e = 1f - (1f - k) * (1f - k);
                    SetAngle(Mathf.Lerp(arcHalfDeg * side, -arcHalfDeg * side, e), 1f);
                    if (k >= 1f)
                    {
                        state = State.Fade;
                        t = 0f;
                        side = -side;   // 다음 베기는 반대 방향
                    }
                    break;
                case State.Fade:
                    t += Time.deltaTime;
                    float a = 1f - Mathf.Clamp01(t / fadeTime);
                    SetAlpha(a);
                    if (a <= 0f) Hide();
                    break;
            }
        }

        void SetAngle(float yawDeg, float alpha)
        {
            hinge.localRotation = Quaternion.Euler(0f, yawDeg, tiltDeg * side);
            SetAlpha(alpha);
        }

        void SetAlpha(float a)
        {
            var c = color;
            c.a *= a;
            mpb.SetColor(BaseColor, c);
            blade.SetPropertyBlock(mpb);
        }
    }
}
