using System;
using System.Runtime.InteropServices;
using System.Text;
using NUnit.Framework;
using UnityEngine;

namespace Popgun.Sdk.Tests
{
    public sealed class PopgunSdkTests
    {
        [Test]
        public void NativePluginLoadsAndMatchesAbi()
        {
            Assert.DoesNotThrow(NativeBindings.VerifyAbi);
            Assert.AreEqual(NativeBindings.ExpectedAbiVersion, NativeBindings.popgun_abi_version());
            Assert.AreEqual(Marshal.SizeOf<PopgunEntity>(), NativeBindings.popgun_entity_size());
            Assert.AreEqual(Marshal.SizeOf<PopgunNetStats>(), NativeBindings.popgun_net_stats_size());
            Assert.AreEqual(Marshal.SizeOf<PopgunObstacle>(), NativeBindings.popgun_obstacle_size());
        }

        [Test]
        public void SpaceObstaclesRequireLoadedMap()
        {
            IntPtr handle = NativeBindings.popgun_client_create();
            Assert.AreNotEqual(IntPtr.Zero, handle);
            try
            {
                Assert.AreEqual(uint.MaxValue, NativeBindings.popgun_space_obstacles(handle, null, 0));
            }
            finally
            {
                NativeBindings.popgun_client_destroy(handle);
            }
        }

        [Test]
        public void NativeClientLifecycleAndSafetyChecksSucceed()
        {
            IntPtr handle = NativeBindings.popgun_client_create();
            Assert.AreNotEqual(IntPtr.Zero, handle);
            try
            {
                Assert.AreEqual(1, NativeBindings.popgun_client_set_rules_name(handle, "space"));
                Assert.AreEqual(1, NativeBindings.popgun_client_set_player_name(handle, "UnityTestPilot"));
                Assert.AreEqual(0, NativeBindings.popgun_client_is_connected(handle));

                // Non-finite and negative delta times must be safely ignored.
                NativeBindings.popgun_client_poll(handle, double.NaN);
                NativeBindings.popgun_client_poll(handle, -0.5);
                NativeBindings.popgun_client_poll(handle, 0.016);

                // Missile latch FFI entry point is safe on both live and null handles.
                NativeBindings.popgun_client_set_missile_input(handle, 1);
                NativeBindings.popgun_client_set_missile_input(handle, 0);
                NativeBindings.popgun_client_set_missile_input(IntPtr.Zero, 1);

                byte[] buf = new byte[128];
                uint len = NativeBindings.popgun_client_get_status_text(handle, buf, (uint)buf.Length);
                Assert.Greater(len, 0u);
                string status = Encoding.UTF8.GetString(buf, 0, (int)len);
                Assert.AreEqual("disconnected", status);

                // Deterministic invalid port rejects cleanly and sets human-readable error status.
                Assert.AreEqual(0, NativeBindings.popgun_client_connect(handle, "127.0.0.1:99999"));
                uint errLen = NativeBindings.popgun_client_get_status_text(handle, buf, (uint)buf.Length);
                string errStatus = Encoding.UTF8.GetString(buf, 0, (int)errLen);
                StringAssert.StartsWith("error:", errStatus);

                Assert.AreEqual(1, NativeBindings.popgun_client_get_net_stats(handle, out PopgunNetStats stats));
                Assert.IsFalse(stats.IsConnected);
            }
            finally
            {
                NativeBindings.popgun_client_destroy(handle);
            }

            // Null destroy must be a safe no-op.
            NativeBindings.popgun_client_destroy(IntPtr.Zero);
        }

        [Test]
        public void CoordinateConversionRoundTrips()
        {
            var serverPos = new Vector3(12.5f, -3.25f, -45.0f);
            Vector3 unityPos = PopgunCoords.ServerToUnityPosition(serverPos.x, serverPos.y, serverPos.z);
            Assert.AreEqual(new Vector3(12.5f, -3.25f, 45.0f), unityPos);
            Assert.AreEqual(serverPos, PopgunCoords.UnityToServerPosition(unityPos));
        }

        [Test]
        public void CarrierYawConversionMatchesServerBowAxis()
        {
            Assert.AreEqual(0f, PopgunCoords.CarrierYawRadToUnityDegrees(0f), 1e-4f);
            Assert.AreEqual(90f, PopgunCoords.CarrierYawRadToUnityDegrees(Mathf.PI * 0.5f), 1e-4f);
            Assert.AreEqual(180f, PopgunCoords.CarrierYawRadToUnityDegrees(Mathf.PI), 1e-4f);

            Vector3 bow0 = PopgunCoords.CarrierYawRadToUnityRotation(0f) * Vector3.forward;
            Vector3 bowHalfPi = PopgunCoords.CarrierYawRadToUnityRotation(Mathf.PI * 0.5f) * Vector3.forward;
            Vector3 bowPi = PopgunCoords.CarrierYawRadToUnityRotation(Mathf.PI) * Vector3.forward;

            Assert.AreEqual(0f, Vector3.Distance(Vector3.forward, bow0), 1e-4f);
            Assert.AreEqual(0f, Vector3.Distance(Vector3.right, bowHalfPi), 1e-4f);
            Assert.AreEqual(0f, Vector3.Distance(Vector3.back, bowPi), 1e-4f);
        }

        [Test]
        public void GetConfigF64AndCarrierPoseGuardsHandleEdgeCases()
        {
            var go = new GameObject("PopgunSdkTestClient");
            try
            {
                var client = go.AddComponent<PopgunClient>();
                Assert.AreEqual(4, client.GetConfigF64(null, out _));
                Assert.AreEqual(4, client.GetConfigF64("", out _));
                Assert.AreEqual(4, client.GetConfigF64("max_speed", out _));
                Assert.IsFalse(client.TryGetConfigF64("max_speed", out _));

                Assert.AreEqual(0, client.TryGetCarrierPose(1, null, out _));
                Assert.AreEqual(0, client.TryGetCarrierPose(1, new float[2], out _));
                Assert.AreEqual(NativeBindings.SpaceNoMap, client.TryGetCarrierPose(1, new float[3], out _));
                Assert.AreEqual(NativeBindings.SpaceNoMap, client.TryGetCarrierRoll(1, out _));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void MapLoaderInactivityTimerResetsOnProgressAndExpiresOnStall()
        {
            float elapsed = 0f;
            ulong lastBytes = 0;

            Assert.IsFalse(PopgunMapLoader.AdvanceInactivityTimer(ref elapsed, ref lastBytes, 0, 4.0f, 5.0f));
            Assert.AreEqual(4.0f, elapsed, 0.001f);

            // Progress resets inactivity timer even after accumulating near the timeout.
            Assert.IsFalse(PopgunMapLoader.AdvanceInactivityTimer(ref elapsed, ref lastBytes, 1024, 4.0f, 5.0f));
            Assert.AreEqual(0f, elapsed, 0.001f);
            Assert.AreEqual(1024UL, lastBytes);

            // Stalling at the same byte count for 5s triggers timeout.
            Assert.IsFalse(PopgunMapLoader.AdvanceInactivityTimer(ref elapsed, ref lastBytes, 1024, 3.0f, 5.0f));
            Assert.IsTrue(PopgunMapLoader.AdvanceInactivityTimer(ref elapsed, ref lastBytes, 1024, 2.0f, 5.0f));
        }
    }
}
