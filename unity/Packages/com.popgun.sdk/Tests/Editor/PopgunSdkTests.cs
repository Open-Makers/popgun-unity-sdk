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
        public void SpaceObstaclesAreExportedFromRulesSpace()
        {
            PopgunObstacle[] obstacles = PopgunClient.GetSpaceObstacles();
            Assert.IsNotNull(obstacles);
            Assert.Greater(obstacles.Length, 0, "Expected authoritative obstacles from rules-space.");
            Assert.Greater(obstacles[0].Radius, 0f);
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
    }
}
