using UnityEngine;

namespace DeltaAux.Flight.Fbw
{
    /// <summary>
    /// Unity (left-handed, +Z nose) ↔ FBW core frame (right-handed, -Z nose = Godot) conversion. Both +X right, +Y up.
    ///   position · velocity · force (polar vectors):   (x, y, z) ↔ (x, y, -z)
    ///   angular velocity · torque (axial vectors):     (x, y, z) ↔ (-x, -y, z)
    ///   quaternion:                                    (x, y, z, w) ↔ (-x, -y, z, w)
    /// Check: Unity pitch + = nose down, yaw + = right turn, roll + = left roll /
    ///        core pitch + = nose up, yaw + = left turn, roll + = left roll → only x · y flip sign.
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
