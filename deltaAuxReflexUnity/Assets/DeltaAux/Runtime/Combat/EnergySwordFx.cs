using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Energy sword visuals (child of the cockpit rig). Hit detection is in ShipWeapons; this only draws.
    ///   ReadyPose() while charging — sword held out to the side
    ///   Swing()     slash — swings in a fan, alternating left↔right
    /// The blade is a single long glowing box (no external assets). Replace the shape when redesigning.
    /// </summary>
    public sealed class EnergySwordFx : MonoBehaviour
    {
        public Color color = new Color(0.35f, 0.85f, 1f, 0.9f);
        public float swingTime = 0.18f;
        public float fadeTime = 0.16f;
        [Tooltip("Grip position (rig local)")]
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
                        side = -side;   // next slash goes the other way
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
