using UnityEngine;

namespace Popgun.Sdk
{
    /// <summary>
    /// Single conversion boundary between PopGun server coordinates (right-handed Y-up: +X right, +Y up, -Z forward)
    /// and Unity world coordinates (left-handed Y-up: +X right, +Y up, +Z forward).
    /// </summary>
    public static class PopgunCoords
    {
        public static Vector3 ServerToUnityPosition(float x, float y, float z) => new Vector3(x, y, -z);

        public static Vector3 ServerToUnityPosition(in PopgunEntity entity) =>
            new Vector3(entity.X, entity.Y, -entity.Z);

        public static Vector3 ServerToUnityPosition(in PopgunObstacle obstacle) =>
            new Vector3(obstacle.X, obstacle.Y, -obstacle.Z);

        public static Vector3 UnityToServerPosition(Vector3 pos) => new Vector3(pos.x, pos.y, -pos.z);

        public static Vector3 UnityToServerDirection(Vector3 dir) => new Vector3(dir.x, dir.y, -dir.z);

        /// <summary>
        /// Converts a server yaw angle (radians, CCW around +Y from -Z) to Unity Euler Y degrees (CW around +Y from +Z).
        /// </summary>
        public static float ServerYawRadToUnityDegrees(float yawRad) => -yawRad * Mathf.Rad2Deg;

        /// <summary>
        /// Converts a server pitch angle (radians, positive nose-up) to Unity Euler X degrees (negative nose-up).
        /// </summary>
        public static float ServerPitchRadToUnityDegrees(float pitchRad) => -pitchRad * Mathf.Rad2Deg;

        public static float CarrierYawRadToUnityDegrees(float yawRad) => yawRad * Mathf.Rad2Deg;

        public static Quaternion CarrierYawRadToUnityRotation(float yawRad) =>
            Quaternion.Euler(0f, CarrierYawRadToUnityDegrees(yawRad), 0f);
    }
}
