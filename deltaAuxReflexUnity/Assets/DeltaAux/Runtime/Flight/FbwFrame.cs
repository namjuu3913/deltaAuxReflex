using UnityEngine;

namespace DeltaAux.Flight.Fbw
{
    /// <summary>
    /// Unity(왼손, +Z 기수) ↔ FBW 코어 좌표계(오른손, -Z 기수 = Godot) 변환. 둘 다 +X 오른쪽, +Y 위.
    ///   위치·속도·힘 (극벡터):     (x, y, z) ↔ (x, y, -z)
    ///   각속도·토크 (축벡터):      (x, y, z) ↔ (-x, -y, z)
    ///   쿼터니언:                  (x, y, z, w) ↔ (-x, -y, z, w)
    /// 확인: Unity 피치 + = 기수 내림, 요 + = 우선회, 롤 + = 좌측 롤 /
    ///       코어 피치 + = 기수 올림, 요 + = 좌선회, 롤 + = 좌측 롤 → x·y만 부호가 바뀜.
    /// </summary>
    public static class FbwFrame
    {
        public static Vec3 PolarToCore(Vector3 v) => new Vec3(v.x, v.y, -v.z);
        public static Vector3 PolarFromCore(Vec3 v) => new Vector3(v.x, v.y, -v.z);

        public static Vec3 AxialToCore(Vector3 v) => new Vec3(-v.x, -v.y, v.z);
        public static Vector3 AxialFromCore(Vec3 v) => new Vector3(-v.x, -v.y, v.z);

        public static Quat RotationToCore(Quaternion q) => new Quat(-q.x, -q.y, q.z, q.w);

        public static Vec3 ToVec3(Vector3 v) => new Vec3(v.x, v.y, v.z);
    }
}
