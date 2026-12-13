using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Changes scale while fading alpha to 0, then destroys itself.</summary>
    public sealed class FadeScaleFx : MonoBehaviour
    {
        static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        Color color;
        Vector3 from, to;
        float time, t;
        MeshRenderer r;
        MaterialPropertyBlock mpb;

        public void Init(Color c, Vector3 scaleFrom, Vector3 scaleTo, float duration)
        {
            color = c;
            from = scaleFrom;
            to = scaleTo;
            time = Mathf.Max(duration, 0.01f);
            r = GetComponent<MeshRenderer>();
            mpb = new MaterialPropertyBlock();
            Apply(0f);
        }

        void Update()
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / time);
            Apply(1f - (1f - k) * (1f - k));   // ease out
            if (k >= 1f) Destroy(gameObject);
        }

        void Apply(float k)
        {
            transform.localScale = Vector3.Lerp(from, to, k);
            var c = color;
            c.a = color.a * (1f - k);
            mpb.SetColor(BaseColor, c);
            r.SetPropertyBlock(mpb);
        }
    }
}
