using System;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Networking;

[assembly: InternalsVisibleTo("Popgun.Sdk.EditorTests")]

namespace Popgun.Sdk
{
    /// <summary>
    /// Downloads the server-announced FastDL map file via <see cref="UnityWebRequest"/>,
    /// enforces size limits early, verifies SHA-256 via FFI, and loads bytes into <see cref="PopgunClient"/>.
    /// Call <see cref="Tick"/> each frame while connected and <see cref="Dispose"/> on teardown.
    /// </summary>
    public sealed class PopgunMapLoader : IDisposable
    {
        public const uint MaxDownloadBytes = 32u * 1024u * 1024u;
        public const float DefaultTimeoutSeconds = 5f;

        private sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            private readonly int _maxBytes;
            private readonly MemoryStream _stream;

            public bool ExceededCap { get; private set; }

            public BoundedDownloadHandler(int maxBytes) : base(new byte[64 * 1024])
            {
                _maxBytes = Math.Max(0, maxBytes);
                _stream = new MemoryStream(Math.Min(_maxBytes, 64 * 1024));
            }

            protected override void ReceiveContentLengthHeader(ulong contentLength)
            {
                if (contentLength > (ulong)_maxBytes)
                {
                    ExceededCap = true;
                }
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (ExceededCap || data == null || dataLength < 0)
                {
                    ExceededCap = true;
                    return false;
                }

                if (_stream.Length + dataLength > _maxBytes)
                {
                    ExceededCap = true;
                    return false;
                }

                if (dataLength > 0)
                {
                    _stream.Write(data, 0, dataLength);
                }

                return true;
            }

            public byte[] GetBytes() => _stream.ToArray();

            public new void Dispose()
            {
                _stream.Dispose();
                base.Dispose();
            }
        }

        private ulong _generation;
        private ulong _requestGeneration;
        private uint _lastPlayerId;
        private ulong _lastMapHash;
        private ushort _lastMapEpoch;
        private string _activeUrl = string.Empty;
        private string _activeSha = string.Empty;
        private uint _activeSize;
        private uint _activeMaxBytes;
        private float _waitElapsed;
        private float _inactivityElapsed;
        private ulong _lastDownloadedBytes;
        private UnityWebRequest _request;
        private UnityWebRequestAsyncOperation _op;
        private BoundedDownloadHandler _handler;

        public bool IsMapReady { get; private set; }
        public bool HasMapFailed { get; private set; }
        public string StatusText { get; private set; } = string.Empty;
        public ulong LoadedGeneration { get; private set; }

        public void Reset()
        {
            _generation++;
            DisposeRequest();
            _lastPlayerId = 0;
            _lastMapHash = 0;
            _lastMapEpoch = 0;
            _activeUrl = string.Empty;
            _activeSha = string.Empty;
            _activeSize = 0;
            _activeMaxBytes = 0;
            _waitElapsed = 0f;
            _inactivityElapsed = 0f;
            _lastDownloadedBytes = 0;
            IsMapReady = false;
            HasMapFailed = false;
            StatusText = string.Empty;
        }

        internal static bool AdvanceInactivityTimer(
            ref float elapsed,
            ref ulong lastBytes,
            ulong currentBytes,
            float dt,
            float timeoutSeconds)
        {
            if (currentBytes > lastBytes)
            {
                lastBytes = currentBytes;
                elapsed = 0f;
                return false;
            }

            elapsed += Math.Max(0f, dt);
            return timeoutSeconds > 0f && elapsed >= timeoutSeconds;
        }

        public void Tick(PopgunClient client, float dt, float timeoutSeconds = DefaultTimeoutSeconds)
        {
            if (client == null || !client.IsConnected)
            {
                if (_request != null
                    || IsMapReady
                    || HasMapFailed
                    || _lastPlayerId != 0
                    || _lastMapHash != 0
                    || _lastMapEpoch != 0
                    || !string.IsNullOrEmpty(_activeUrl)
                    || _waitElapsed > 0f
                    || _inactivityElapsed > 0f)
                {
                    Reset();
                }

                return;
            }

            uint playerId = client.PlayerId;
            ulong mapHash = client.MapHash;
            ushort mapEpoch = client.MapEpoch;
            if ((_lastPlayerId != 0 && playerId != 0 && playerId != _lastPlayerId)
                || (_lastMapHash != 0 && mapHash != _lastMapHash)
                || (_lastMapEpoch != 0 && mapEpoch != _lastMapEpoch))
            {
                Reset();
            }

            if (playerId != 0)
            {
                _lastPlayerId = playerId;
            }
            if (mapHash != 0)
            {
                _lastMapHash = mapHash;
            }
            if (mapEpoch != 0)
            {
                _lastMapEpoch = mapEpoch;
            }

            if (IsMapReady)
            {
                return;
            }

            if (_request != null)
            {
                PollInFlight(client, dt, timeoutSeconds);
                return;
            }

            string url = client.MapFileUrl;
            string sha = client.MapFileSha256;
            uint size = client.MapFileSize;

            if (HasMapFailed)
            {
                bool announcementChanged = !string.IsNullOrEmpty(url)
                    && (url != _activeUrl || sha != _activeSha || size != _activeSize);
                if (!announcementChanged)
                {
                    return;
                }

                HasMapFailed = false;
                _waitElapsed = 0f;
            }

            if (string.IsNullOrEmpty(url))
            {
                _waitElapsed += Math.Max(0f, dt);
                StatusText = "waiting for server map announcement";
                if (timeoutSeconds > 0f && _waitElapsed >= timeoutSeconds)
                {
                    Fail("no map announced");
                }

                return;
            }

            StartDownload(url, sha, size);
        }

        public void Dispose()
        {
            Reset();
        }

        private void StartDownload(string url, string sha, uint size)
        {
            _activeUrl = url;
            _activeSha = sha;
            _activeSize = size;
            _waitElapsed = 0f;
            _inactivityElapsed = 0f;
            _lastDownloadedBytes = 0;

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Fail("invalid map URL scheme");
                return;
            }

            if (size == 0 || size > MaxDownloadBytes)
            {
                Fail($"announced map size {size} exceeds limit ({MaxDownloadBytes})");
                return;
            }

            _activeMaxBytes = Math.Min(size, MaxDownloadBytes);
            _requestGeneration = _generation;
            _handler = new BoundedDownloadHandler((int)_activeMaxBytes);
            _request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET)
            {
                downloadHandler = _handler,
                disposeDownloadHandlerOnDispose = false,
                timeout = 0,
            };
            _op = _request.SendWebRequest();
            StatusText = "downloading map...";
        }

        private void PollInFlight(PopgunClient client, float dt, float timeoutSeconds)
        {
            if (_requestGeneration != _generation)
            {
                DisposeRequest();
                return;
            }

            if (_handler.ExceededCap || _request.downloadedBytes > _activeMaxBytes)
            {
                _request.Abort();
                DisposeRequest();
                Fail($"map download exceeded {_activeMaxBytes} bytes");
                return;
            }

            if (!_op.isDone)
            {
                if (AdvanceInactivityTimer(
                    ref _inactivityElapsed,
                    ref _lastDownloadedBytes,
                    _request.downloadedBytes,
                    dt,
                    timeoutSeconds))
                {
                    _request.Abort();
                    DisposeRequest();
                    Fail($"map download stalled ({timeoutSeconds:0.#}s)");
                }

                return;
            }

            UnityWebRequest.Result result = _request.result;
            long statusCode = _request.responseCode;
            string error = _request.error;
            byte[] bytes = _handler.GetBytes();
            ulong completedGen = _requestGeneration;
            DisposeRequest();

            if (completedGen != _generation)
            {
                return;
            }

            if (result != UnityWebRequest.Result.Success || statusCode != 200)
            {
                string detail = string.IsNullOrEmpty(error) ? $"HTTP {statusCode}" : $"HTTP {statusCode} ({error})";
                Fail($"map download failed: {detail}");
                return;
            }

            if (bytes.Length == 0 || (uint)bytes.Length > _activeMaxBytes)
            {
                Fail($"map download size mismatch ({bytes.Length} bytes)");
                return;
            }

            byte verifyRc = client.VerifyMapFile(bytes);
            if (verifyRc != 0)
            {
                Fail(DescribeVerifyError(verifyRc));
                return;
            }

            byte setRc = client.SetMapBytes(bytes);
            if (setRc != 0)
            {
                Fail(DescribeSetError(setRc));
                return;
            }

            IsMapReady = true;
            HasMapFailed = false;
            StatusText = "ready";
            LoadedGeneration++;
        }

        private void Fail(string reason)
        {
            IsMapReady = false;
            HasMapFailed = true;
            StatusText = reason;
        }

        private void DisposeRequest()
        {
            if (_request != null)
            {
                _request.Dispose();
                _request = null;
            }

            if (_handler != null)
            {
                _handler.Dispose();
                _handler = null;
            }

            _op = null;
        }

        private static string DescribeVerifyError(byte rc)
        {
            switch (rc)
            {
                case 1: return "no map file announced";
                case 2: return "map size mismatch";
                case 3: return "map SHA-256 mismatch";
                default: return $"map verification failed ({rc})";
            }
        }

        private static string DescribeSetError(byte rc)
        {
            switch (rc)
            {
                case 1: return "map parse error";
                case 2: return "map hash mismatch";
                default: return $"map load failed ({rc})";
            }
        }
    }
}
