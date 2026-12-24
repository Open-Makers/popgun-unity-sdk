using System.Collections.Generic;
using Popgun.Sdk;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Vector Flight HUD with FreeSpace 2 aspect-seeking missile reticle, toggleable 3-MFD 3D Cockpit View ('V'),
    /// F3/`~` Engine Telemetry overlay with GL sparklines, and 1:1 Godot-parity lobby/settings menu.
    /// </summary>
    public sealed class SpaceArenaHud : MonoBehaviour
    {
        public static readonly string[] DifficultyLabels = { "Easy", "Normal", "Hard" };
        public static readonly string[] WindowModeLabels = { "Windowed", "Maximized", "Fullscreen", "Borderless" };
        public static readonly string[] ResolutionLabels = { "1280x720", "1600x900", "1920x1080", "2560x1440" };

        private static readonly Vector2Int[] ResolutionSizes =
        {
            new Vector2Int(1280, 720),
            new Vector2Int(1600, 900),
            new Vector2Int(1920, 1080),
            new Vector2Int(2560, 1440),
        };

        private const int TelemetryHistoryLen = 60;
        private const float TelemetrySampleInterval = 0.25f;

        private static readonly (string Label, float Deg)[] Cardinals =
        {
            ("N", 0f), ("NE", 45f), ("E", 90f), ("SE", 135f),
            ("S", 180f), ("SW", 225f), ("W", 270f), ("NW", 315f),
        };

        private static readonly (string Tag, Vector3 Pos, Color Col)[] Landmarks =
        {
            ("STN", new Vector3(0f, 180f, 1850f), new Color(0.35f, 0.90f, 1.00f, 0.95f)),
            ("OUT", new Vector3(120f, -160f, -1780f), new Color(0.72f, 0.62f, 1.00f, 0.95f)),
            ("GATE", new Vector3(1150f, 0f, 0f), new Color(1.00f, 0.82f, 0.25f, 0.95f)),
            ("REP", new Vector3(-420f, 110f, 1520f), new Color(0.28f, 0.98f, 0.62f, 0.95f)),
        };

        private SpaceArenaGame _game;
        private string _serverAddr = "127.0.0.1:7777";
        private string _playerName = "Maverick";
        private bool _botsEnabled = true;
        private int _botCount = 4;
        private int _botDifficulty = 1;
        private int _windowMode;
        private int _resolutionIdx = 2;
        private bool _vsyncEnabled = true;
        private bool _hdrEnabled = true;
        private int _volumePercent = 55;
        private bool _showTelemetry;
        private bool _menuOpen = true;
        private bool _connecting;
        private bool _wasClientConnected;
        private string _errorBanner = string.Empty;
        private Vector2 _menuScroll;
        private int _openDropdownId;

        private readonly List<float> _rttSamples = new List<float>(TelemetryHistoryLen);
        private readonly List<float> _bwInSamples = new List<float>(TelemetryHistoryLen);
        private readonly List<float> _bwOutSamples = new List<float>(TelemetryHistoryLen);
        private float _telemetrySampleTimer;
        private float _smoothedFps = 60f;

        private Material _glMat;
        private Texture2D _cardBgTex;
        private Texture2D _telemetryBgTex;
        private Texture2D _headerBgTex;
        private Texture2D _btnBgTex;
        private Texture2D _btnHoverTex;
        private Texture2D _fieldBgTex;
        private Texture2D _sliderTrackTex;
        private Texture2D _sepTex;
        private float _uiScale = 1f;
        private float _styledScale = -1f;
        private bool _stylesReady;
        private GUIStyle _cardStyle;
        private GUIStyle _telemetryCardStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _subTitleStyle;
        private GUIStyle _errorStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _fieldCaptionStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _rightValueStyle;
        private GUIStyle _hudTinyCenter;
        private GUIStyle _hudSmallLeft;
        private GUIStyle _hudSmallCenter;
        private GUIStyle _hudSmallRight;
        private GUIStyle _hudBannerStyle;
        private GUIStyle _mfdHeaderStyle;
        private GUIStyle _mfdValueStyle;
        private GUIStyle _telemetryHeaderStyle;
        private GUIStyle _telemetryLineStyle;
        private GUIStyle _telemetryTinyRightStyle;
        private GUIStyle _btnStyle;
        private GUIStyle _dropdownBtnStyle;
        private GUIStyle _dropdownItemStyle;
        private GUIStyle _primaryBtnStyle;
        private GUIStyle _linkBtnStyle;
        private GUIStyle _creditTextStyle;
        private GUIStyle _fieldStyle;
        private GUIStyle _sliderStyle;
        private GUIStyle _sliderThumbStyle;
        private GUIStyle _toggleStyle;

        public bool IsMenuOpen => _menuOpen;
        public bool IsTelemetryVisible => _showTelemetry;

        private float Vw => Screen.width / _uiScale;
        private float Vh => Screen.height / _uiScale;

        public static float ComputeUiScale(int screenW, int screenH)
        {
            if (screenW <= 0 || screenH <= 0)
            {
                return 1f;
            }

            float scale = Mathf.Min(screenW / 1280f, screenH / 720f);
            return Mathf.Clamp(scale, 1.0f, 4.0f);
        }

        private float SVal(float v) => v * _uiScale;

        private Rect SRect(float x, float y, float w, float h) =>
            new Rect(x * _uiScale, y * _uiScale, w * _uiScale, h * _uiScale);

        private Rect SRect(Rect r) =>
            new Rect(r.x * _uiScale, r.y * _uiScale, r.width * _uiScale, r.height * _uiScale);

        private int ScaledFont(int basePx) => Mathf.Max(9, Mathf.RoundToInt(basePx * _uiScale));

        public static float ComputeSeekerConeRadius(float virtualHeight, float verticalFovDeg)
        {
            float halfFovTan = Mathf.Max(Mathf.Tan(verticalFovDeg * 0.5f * Mathf.Deg2Rad), 0.1f);
            float r = Mathf.Tan(SpaceArenaGame.MissileLockConeDeg * Mathf.Deg2Rad) * (virtualHeight * 0.5f) / halfFovTan;
            return Mathf.Clamp(r, 48f, virtualHeight * 0.34f);
        }

        public static Vector2 ComputeOffscreenDirection(Vector3 cameraLocalPos)
        {
            Vector2 d = new Vector2(cameraLocalPos.x, -cameraLocalPos.y);
            if (d.sqrMagnitude < 0.0001f)
            {
                return new Vector2(0f, -1f);
            }
            return d.normalized;
        }

        public void Initialize(SpaceArenaGame game)
        {
            _game = game;
            _serverAddr = PlayerPrefs.GetString("SpaceArena.ServerAddr", _serverAddr);
            _playerName = PlayerPrefs.GetString("SpaceArena.PlayerName", _playerName);
            _botsEnabled = PlayerPrefs.GetInt("SpaceArena.BotsEnabled", 1) != 0;
            _botCount = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.BotCount", _botCount), 0, 24);
            _botDifficulty = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.BotDiff", _botDifficulty), 0, 2);
            _windowMode = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.WindowMode", DetectCurrentWindowMode()), 0, 3);
            _resolutionIdx = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.ResolutionIdx", _resolutionIdx), 0, ResolutionSizes.Length - 1);
            _vsyncEnabled = PlayerPrefs.GetInt("SpaceArena.VSync", 1) != 0;
            _hdrEnabled = PlayerPrefs.GetInt("SpaceArena.Hdr", 1) != 0;
            _volumePercent = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.VolumePct", _volumePercent), 0, 100);

            QualitySettings.vSyncCount = _vsyncEnabled ? 1 : 0;
            ApplyHdrSetting(_hdrEnabled);
            if (_game.Audio != null)
            {
                _game.Audio.MasterVolume = _volumePercent / 100f;
            }
        }

        private uint EffectiveBotCount => _botsEnabled ? (uint)_botCount : 0u;

        private static int DetectCurrentWindowMode()
        {
            return Screen.fullScreenMode switch
            {
                FullScreenMode.Windowed => 0,
                FullScreenMode.MaximizedWindow => 1,
                FullScreenMode.ExclusiveFullScreen => 2,
                FullScreenMode.FullScreenWindow => 3,
                _ => Screen.fullScreen ? 2 : 0,
            };
        }

        private void ApplyWindowMode(int modeIdx)
        {
            _windowMode = Mathf.Clamp(modeIdx, 0, 3);
            PlayerPrefs.SetInt("SpaceArena.WindowMode", _windowMode);
            Vector2Int res = ResolutionSizes[Mathf.Clamp(_resolutionIdx, 0, ResolutionSizes.Length - 1)];

            switch (_windowMode)
            {
                case 0:
                    Screen.SetResolution(res.x, res.y, FullScreenMode.Windowed);
                    break;
                case 1:
                    Screen.fullScreenMode = FullScreenMode.MaximizedWindow;
                    break;
                case 2:
                    Screen.SetResolution(Display.main.systemWidth, Display.main.systemHeight, FullScreenMode.ExclusiveFullScreen);
                    break;
                case 3:
                    Screen.SetResolution(Display.main.systemWidth, Display.main.systemHeight, FullScreenMode.FullScreenWindow);
                    break;
            }
        }

        private void ApplyResolution(int resIdx)
        {
            _resolutionIdx = Mathf.Clamp(resIdx, 0, ResolutionSizes.Length - 1);
            PlayerPrefs.SetInt("SpaceArena.ResolutionIdx", _resolutionIdx);
            if (_windowMode == 0)
            {
                Vector2Int res = ResolutionSizes[_resolutionIdx];
                Screen.SetResolution(res.x, res.y, FullScreenMode.Windowed);
            }
        }

        private void ApplyHdrSetting(bool enabled)
        {
            _hdrEnabled = enabled;
            PlayerPrefs.SetInt("SpaceArena.Hdr", enabled ? 1 : 0);
            if (!Application.isEditor)
            {
                if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset urp)
                {
                    urp.supportsHDR = enabled;
                }
                if (QualitySettings.renderPipeline is UniversalRenderPipelineAsset qUrp)
                {
                    qUrp.supportsHDR = enabled;
                }
            }
            if (_game != null && _game.MainCamera != null)
            {
                _game.MainCamera.allowHDR = enabled;
            }
        }

        public void SetServerAddress(string addr)
        {
            if (!string.IsNullOrWhiteSpace(addr))
            {
                _serverAddr = addr.Trim();
                PlayerPrefs.SetString("SpaceArena.ServerAddr", _serverAddr);
            }
        }

        public void CloseMenu()
        {
            _menuOpen = false;
            _openDropdownId = 0;
        }

        public void ConnectFromLaunchUrl(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr) || _game == null)
            {
                return;
            }

            SetServerAddress(addr);
            _errorBanner = string.Empty;
            bool started = _game.ConnectToServer(_serverAddr, _playerName, EffectiveBotCount, (byte)_botDifficulty);
            _connecting = started;
            if (!started && _game.Client != null)
            {
                _errorBanner = string.IsNullOrEmpty(_game.Client.StatusText)
                    ? "Invalid server address."
                    : _game.Client.StatusText;
                _menuOpen = true;
            }
        }

        private void Update()
        {
            float dt = Mathf.Max(Time.unscaledDeltaTime, 0.0001f);
            _smoothedFps = Mathf.Lerp(_smoothedFps, 1f / dt, 0.12f);

            bool typingInField = GUIUtility.keyboardControl != 0;
            if (Input.GetKeyDown(KeyCode.F3) || (!typingInField && Input.GetKeyDown(KeyCode.BackQuote)))
            {
                _showTelemetry = !_showTelemetry;
            }

            if (Input.GetKeyDown(KeyCode.F11)
                || ((Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) && Input.GetKeyDown(KeyCode.Return)))
            {
                ApplyWindowMode(_windowMode == 0 ? 2 : 0);
            }

            PopgunClient client = _game != null ? _game.Client : null;
            bool connected = client != null && client.IsConnected;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _openDropdownId = 0;
                if (!_menuOpen && _showTelemetry && connected)
                {
                    _showTelemetry = false;
                }
                else
                {
                    _menuOpen = !_menuOpen;
                }
            }

            if (client == null)
            {
                return;
            }

            if (connected && !_wasClientConnected)
            {
                _connecting = false;
                _errorBanner = string.Empty;
                _menuOpen = false;
                _openDropdownId = 0;
            }
            else if (!connected && _wasClientConnected)
            {
                ClearTelemetrySamples();
            }
            _wasClientConnected = connected;

            if (_connecting && !connected && !client.IsConnecting)
            {
                _connecting = false;
                string status = client.StatusText ?? string.Empty;
                _errorBanner = status.StartsWith("error:")
                    ? status
                    : "Server not responding (connection timed out). Check IP:Port and server status.";
                _menuOpen = true;
            }

            _telemetrySampleTimer += dt;
            if (_telemetrySampleTimer >= TelemetrySampleInterval)
            {
                _telemetrySampleTimer = 0f;
                PopgunNetStats s = client.NetStats;
                PushSample(_rttSamples, connected ? (float)s.RttMs : 0f);
                PushSample(_bwInSamples, connected ? (float)s.RxKbps : 0f);
                PushSample(_bwOutSamples, connected ? (float)s.TxKbps : 0f);
            }
        }

        private static void PushSample(List<float> list, float v)
        {
            if (list.Count >= TelemetryHistoryLen)
            {
                list.RemoveAt(0);
            }
            list.Add(Mathf.Max(0f, v));
        }

        private void ClearTelemetrySamples()
        {
            _rttSamples.Clear();
            _bwInSamples.Clear();
            _bwOutSamples.Clear();
        }

        private void OnDestroy()
        {
            if (_glMat != null) Destroy(_glMat);
            if (_cardBgTex != null) Destroy(_cardBgTex);
            if (_telemetryBgTex != null) Destroy(_telemetryBgTex);
            if (_headerBgTex != null) Destroy(_headerBgTex);
            if (_btnBgTex != null) Destroy(_btnBgTex);
            if (_btnHoverTex != null) Destroy(_btnHoverTex);
            if (_fieldBgTex != null) Destroy(_fieldBgTex);
            if (_sliderTrackTex != null) Destroy(_sliderTrackTex);
            if (_sepTex != null) Destroy(_sepTex);
        }

        private void OnGUI()
        {
            if (_game == null || _game.Client == null)
            {
                return;
            }

            _uiScale = ComputeUiScale(Screen.width, Screen.height);
            EnsureGuiStyles();
            EnsureGlMaterial();

            PopgunClient client = _game.Client;
            bool connected = client.IsConnected;

            if (connected)
            {
                if (Event.current.type == EventType.Repaint && _glMat != null)
                {
                    GL.PushMatrix();
                    _glMat.SetPass(0);
                    GL.LoadPixelMatrix(0f, Vw, Vh, 0f);

                    if (_game.IsCockpitCamera)
                    {
                        DrawCockpitGl();
                    }

                    DrawFlightHudGl();
                    GL.PopMatrix();
                }

                if (_game.IsCockpitCamera)
                {
                    DrawCockpitLabels();
                }

                DrawFlightHudLabels(client);
            }

            if (_showTelemetry)
            {
                DrawTelemetry(client);
            }

            if (_menuOpen || !connected)
            {
                DrawLobbyMenu(client);
            }
        }

        private void EnsureGlMaterial()
        {
            if (_glMat != null)
            {
                return;
            }

            Material template = Resources.Load<Material>("Materials/GlColoredTemplate");
            Shader shader = template != null ? template.shader : Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
            {
                return;
            }

            _glMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _glMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _glMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _glMat.SetInt("_Cull", (int)CullMode.Off);
            _glMat.SetInt("_ZWrite", 0);
            _glMat.SetInt("_ZTest", (int)CompareFunction.Always);
        }

        private void EnsureGuiStyles()
        {
            if (_stylesReady && Mathf.Abs(_uiScale - _styledScale) <= 0.02f)
            {
                return;
            }
            _stylesReady = true;
            _styledScale = _uiScale;

            if (_cardBgTex == null) _cardBgTex = MakeSolidTex(new Color(0.05f, 0.06f, 0.14f, 0.94f));
            if (_telemetryBgTex == null) _telemetryBgTex = MakeSolidTex(new Color(0.04f, 0.06f, 0.14f, 0.88f));
            if (_headerBgTex == null) _headerBgTex = MakeSolidTex(new Color(0.07f, 0.12f, 0.24f, 0.96f));
            if (_btnBgTex == null) _btnBgTex = MakeSolidTex(new Color(0.10f, 0.20f, 0.34f, 0.96f));
            if (_btnHoverTex == null) _btnHoverTex = MakeSolidTex(new Color(0.16f, 0.42f, 0.62f, 0.99f));
            if (_fieldBgTex == null) _fieldBgTex = MakeSolidTex(new Color(0.07f, 0.10f, 0.20f, 0.96f));
            if (_sliderTrackTex == null) _sliderTrackTex = MakeSolidTex(new Color(0.10f, 0.16f, 0.28f, 0.96f));
            if (_sepTex == null) _sepTex = MakeSolidTex(new Color(0.20f, 0.55f, 0.72f, 0.42f));

            int padH = Mathf.RoundToInt(18f * _uiScale);
            int padV = Mathf.RoundToInt(14f * _uiScale);
            int fieldPadH = Mathf.RoundToInt(10f * _uiScale);
            int fieldPadV = Mathf.RoundToInt(6f * _uiScale);

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _cardBgTex, textColor = new Color(0.86f, 0.94f, 1.0f) },
                padding = new RectOffset(padH, padH, padV, padV),
            };

            _telemetryCardStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _telemetryBgTex, textColor = new Color(0.86f, 0.94f, 1.0f) },
                padding = new RectOffset(Mathf.RoundToInt(12f * _uiScale), Mathf.RoundToInt(12f * _uiScale), Mathf.RoundToInt(10f * _uiScale), Mathf.RoundToInt(10f * _uiScale)),
            };

            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(20),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.18f, 0.95f, 1.0f) },
            };

            _subTitleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                wordWrap = true,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.76f, 0.88f, 0.98f) },
            };

            _errorStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                wordWrap = true,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(1.0f, 0.42f, 0.48f) },
            };

            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.18f, 0.95f, 1.0f) },
            };

            _fieldCaptionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.55f, 0.85f, 1.0f) },
            };

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.86f, 0.94f, 1.0f) },
            };

            _rightValueStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = new Color(0.88f, 0.96f, 1.0f) },
            };

            _hudTinyCenter = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(11),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.82f, 0.95f, 1.0f, 0.94f) },
            };

            _hudSmallLeft = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.75f, 0.95f, 1.0f, 0.95f) },
            };

            _hudSmallCenter = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(14),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.78f, 0.96f, 1.0f, 0.96f) },
            };

            _hudSmallRight = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(12),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = new Color(0.72f, 0.90f, 0.98f, 0.92f) },
            };

            _hudBannerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(16),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white },
            };

            _mfdHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(11),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.42f, 0.86f, 0.98f, 0.92f) },
            };

            _mfdValueStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(14),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.86f, 0.98f, 1.0f, 0.96f) },
            };

            _telemetryHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(12),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.20f, 0.95f, 1.0f) },
            };

            _telemetryLineStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(11),
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.84f, 0.93f, 1.0f) },
            };

            _telemetryTinyRightStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(9),
                alignment = TextAnchor.UpperRight,
                normal = { textColor = new Color(0.62f, 0.78f, 0.92f, 0.85f) },
            };

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(fieldPadH, fieldPadH, fieldPadV, fieldPadV),
                normal = { background = _btnBgTex, textColor = new Color(0.88f, 0.98f, 1.0f) },
                hover = { background = _btnHoverTex, textColor = Color.white },
                active = { background = _btnHoverTex, textColor = Color.white },
                onNormal = { background = _btnHoverTex, textColor = Color.white },
                onHover = { background = _btnHoverTex, textColor = Color.white },
            };

            _dropdownBtnStyle = new GUIStyle(_btnStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _fieldBgTex, textColor = new Color(0.92f, 0.98f, 1.0f) },
            };

            _dropdownItemStyle = new GUIStyle(_btnStyle)
            {
                fontSize = ScaledFont(12),
                alignment = TextAnchor.MiddleLeft,
            };

            _primaryBtnStyle = new GUIStyle(_btnStyle)
            {
                fontSize = ScaledFont(14),
                normal = { background = _btnHoverTex, textColor = Color.white },
            };

            _linkBtnStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(11),
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(2, 2, 1, 1),
                normal = { textColor = new Color(0.32f, 0.92f, 1.0f) },
                hover = { textColor = Color.white },
                active = { textColor = new Color(1.0f, 0.82f, 0.36f) },
            };

            _creditTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = ScaledFont(11),
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(2, 2, 1, 1),
                normal = { textColor = new Color(0.58f, 0.68f, 0.82f) },
            };

            _fieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = ScaledFont(14),
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(fieldPadH, fieldPadH, fieldPadV, fieldPadV),
                normal = { background = _fieldBgTex, textColor = new Color(0.92f, 0.98f, 1.0f) },
                focused = { background = _fieldBgTex, textColor = Color.white },
            };

            _sliderStyle = new GUIStyle(GUI.skin.horizontalSlider)
            {
                fixedHeight = Mathf.RoundToInt(12f * _uiScale),
                margin = new RectOffset(4, 4, Mathf.RoundToInt(8f * _uiScale), Mathf.RoundToInt(6f * _uiScale)),
                normal = { background = _sliderTrackTex },
            };

            _sliderThumbStyle = new GUIStyle(GUI.skin.horizontalSliderThumb)
            {
                fixedWidth = Mathf.RoundToInt(16f * _uiScale),
                fixedHeight = Mathf.RoundToInt(20f * _uiScale),
                normal = { background = _btnHoverTex },
                hover = { background = _btnHoverTex },
                active = { background = _btnHoverTex },
            };

            _toggleStyle = new GUIStyle(GUI.skin.toggle)
            {
                fontSize = ScaledFont(13),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(Mathf.RoundToInt(22f * _uiScale), 4, 2, 2),
                normal = { textColor = new Color(0.86f, 0.95f, 1.0f) },
                onNormal = { textColor = new Color(0.42f, 0.98f, 0.86f) },
                hover = { textColor = Color.white },
                onHover = { textColor = Color.white },
            };
        }

        private static Texture2D MakeSolidTex(Color col)
        {
            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            Color[] px = { col, col, col, col };
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        // =====================================================================
        // Vector Flight HUD (GL)
        // =====================================================================

        private void DrawFlightHudGl()
        {
            float w = Vw;
            float h = Vh;
            Vector2 center = new Vector2(w * 0.5f, h * 0.5f);

            // Top status bar + compass backdrop
            DrawRect(new Rect(0f, 0f, w, 34f), new Color(0.02f, 0.05f, 0.10f, 0.72f));
            DrawLine(new Vector2(0f, 34f), new Vector2(w, 34f), 1.5f, new Color(0.22f, 0.78f, 0.96f, 0.45f));

            DrawCompassGl(center.x, 40f);

            // Shield & Hull hit flash edge vignettes
            if (_game.ShieldFlash > 0.01f)
            {
                float a = _game.ShieldFlash * 0.30f;
                Color shd = new Color(0.24f, 0.88f, 1.0f, a);
                DrawRect(new Rect(0f, 0f, w, 24f), shd);
                DrawRect(new Rect(0f, h - 24f, w, 24f), shd);
                DrawRect(new Rect(0f, 24f, 24f, h - 48f), shd);
                DrawRect(new Rect(w - 24f, 24f, 24f, h - 48f), shd);
            }

            if (_game.DamageFlash > 0.01f)
            {
                float a = _game.DamageFlash * 0.34f;
                Color dmg = new Color(1.0f, 0.14f, 0.18f, a);
                DrawRect(new Rect(0f, 0f, w, 26f), dmg);
                DrawRect(new Rect(0f, h - 26f, w, 26f), dmg);
                DrawRect(new Rect(0f, 26f, 26f, h - 52f), dmg);
                DrawRect(new Rect(w - 26f, 26f, 26f, h - 52f), dmg);
            }

            if (_game.IsPlayerDead)
            {
                DrawRect(new Rect(center.x - 210f, center.y - 34f, 420f, 68f), new Color(0.14f, 0.02f, 0.04f, 0.84f));
                DrawRectOutline(new Rect(center.x - 210f, center.y - 34f, 420f, 68f), 1.8f, new Color(1f, 0.28f, 0.32f, 0.9f));
                return;
            }

            // FreeSpace 2 aspect-seeking missile cone ring (16 dashed segments, FOV-projected onto ship boresight)
            Camera seekerCam = _game.MainCamera;
            float seekerR = ComputeSeekerConeRadius(h, seekerCam != null ? seekerCam.fieldOfView : 60f);
            Vector2 seekerCenter = center;
            if (seekerCam != null && _game.HasOwnShip)
            {
                Vector3 bsp = seekerCam.WorldToScreenPoint(_game.OwnPosition + _game.OwnForward * SpaceArenaGame.MissileLockRange);
                if (bsp.z > 0.5f)
                {
                    seekerCenter = new Vector2(
                        Mathf.Clamp(bsp.x / _uiScale, w * 0.25f, w * 0.75f),
                        Mathf.Clamp(h - bsp.y / _uiScale, h * 0.20f, h * 0.80f));
                }
            }
            Color seekerCol = _game.IsMissileLocked
                ? new Color(1.0f, 0.26f, 0.24f, 0.78f)
                : (_game.MissileLockTargetId != 0
                    ? new Color(1.0f, 0.78f, 0.20f, 0.62f)
                    : new Color(0.25f, 0.85f, 1.0f, 0.22f));
            for (int s = 0; s < 16; s++)
            {
                float a0 = (s / 16f) * Mathf.PI * 2f + 0.04f;
                float a1 = ((s + 0.62f) / 16f) * Mathf.PI * 2f;
                DrawArc(seekerCenter, seekerR, a0, a1, 3, 1.5f, seekerCol);
            }

            // Center deadzone ring + gun reticle
            Color cyanDim = new Color(0.32f, 0.92f, 1.0f, 0.36f);
            Color cyanBright = new Color(0.38f, 0.96f, 1.0f, 0.88f);
            DrawArc(center, SpaceArenaGame.VJoyDeadzone, 0f, Mathf.PI * 2f, 24, 1.4f, cyanDim);
            DrawLine(center + new Vector2(-22f, 0f), center + new Vector2(-15f, 0f), 1.6f, cyanBright);
            DrawLine(center + new Vector2(15f, 0f), center + new Vector2(22f, 0f), 1.6f, cyanBright);
            DrawLine(center + new Vector2(0f, -22f), center + new Vector2(0f, -15f), 1.6f, cyanBright);
            DrawLine(center + new Vector2(0f, 15f), center + new Vector2(0f, 22f), 1.6f, cyanBright);
            DrawRect(new Rect(center.x - 1.5f, center.y - 1.5f, 3f, 3f), cyanBright);

            // Hitmarker 'X'
            if (_game.HitMarkerTimer > 0f)
            {
                float ha = Mathf.Clamp01(_game.HitMarkerTimer / 0.18f);
                Color hitCol = new Color(1.0f, 0.86f, 0.28f, ha);
                DrawLine(center + new Vector2(-11f, -11f), center + new Vector2(-4f, -4f), 2.2f, hitCol);
                DrawLine(center + new Vector2(11f, -11f), center + new Vector2(4f, -4f), 2.2f, hitCol);
                DrawLine(center + new Vector2(-11f, 11f), center + new Vector2(-4f, 4f), 2.2f, hitCol);
                DrawLine(center + new Vector2(11f, 11f), center + new Vector2(4f, 4f), 2.2f, hitCol);
            }

            // Virtual Joystick tether & cursor
            Vector2 vj = _game.VJoy;
            float vjMag = vj.magnitude;
            Vector2 cursor = center + vj;
            if (vjMag > SpaceArenaGame.VJoyDeadzone)
            {
                bool maxed = vjMag >= SpaceArenaGame.VJoyMaxRadius * 0.92f;
                Color tetherCol = maxed
                    ? new Color(1.0f, 0.78f, 0.24f, 0.78f)
                    : new Color(0.36f, 0.94f, 1.0f, 0.62f);
                DrawDashedLine(center + vj.normalized * SpaceArenaGame.VJoyDeadzone, cursor, 8f, 5f, 1.6f, tetherCol);
            }

            Color curCol = new Color(0.45f, 1.0f, 0.92f, 0.95f);
            DrawArc(cursor, 6.5f, 0f, Mathf.PI * 2f, 16, 1.6f, curCol);
            DrawRect(new Rect(cursor.x - 1.5f, cursor.y - 1.5f, 3f, 3f), Color.white);

            // Bottom-left compact Shield + Hull + Throttle card when in Chase mode
            if (!_game.IsCockpitCamera)
            {
                Rect panel = new Rect(16f, h - 104f, 264f, 88f);
                DrawRect(panel, new Color(0.03f, 0.06f, 0.12f, 0.78f));
                DrawRectOutline(panel, 1.3f, new Color(0.24f, 0.80f, 0.96f, 0.55f));

                float shdFrac = Mathf.Clamp01(_game.LocalShield / SpaceArenaGame.PlayerMaxShield);
                Color shdCol = shdFrac > 0.25f
                    ? new Color(0.28f, 0.90f, 1.00f, 0.96f)
                    : new Color(0.45f, 0.70f, 1.00f, 0.92f);
                DrawRect(new Rect(panel.x + 74f, panel.y + 12f, 176f, 10f), new Color(0.08f, 0.13f, 0.20f, 0.95f));
                if (shdFrac > 0.005f)
                {
                    DrawRect(new Rect(panel.x + 75f, panel.y + 13f, 174f * shdFrac, 8f), shdCol);
                }

                float hullFrac = Mathf.Clamp01(_game.LocalHull / SpaceArenaGame.PlayerMaxHp);
                Color hullCol = hullFrac > 0.55f
                    ? new Color(0.24f, 0.96f, 0.62f, 0.95f)
                    : (hullFrac > 0.28f ? new Color(1.0f, 0.78f, 0.22f, 0.95f) : new Color(1.0f, 0.25f, 0.30f, 0.95f));
                DrawRect(new Rect(panel.x + 74f, panel.y + 31f, 176f, 11f), new Color(0.08f, 0.13f, 0.20f, 0.95f));
                DrawRect(new Rect(panel.x + 75f, panel.y + 32f, 174f * hullFrac, 9f), hullCol);

                float thrFrac = Mathf.Clamp01(Mathf.Abs(_game.EffectiveThrottle));
                Color thrCol = _game.IsBoosting
                    ? new Color(1.0f, 0.78f, 0.22f, 0.95f)
                    : (_game.IsMatchingSpeed
                        ? new Color(0.28f, 1.00f, 0.76f, 0.95f)
                        : new Color(0.30f, 0.86f, 1.0f, 0.95f));
                DrawRect(new Rect(panel.x + 74f, panel.y + 51f, 176f, 9f), new Color(0.08f, 0.13f, 0.20f, 0.95f));
                DrawRect(new Rect(panel.x + 75f, panel.y + 52f, 174f * thrFrac, 7f), thrCol);
            }

            DrawEnemyIndicatorsGl(center);
        }

        private void DrawCompassGl(float cx, float topY)
        {
            const float halfW = 195f;
            Rect strip = new Rect(cx - halfW, topY, halfW * 2f, 22f);
            DrawRect(strip, new Color(0.02f, 0.05f, 0.10f, 0.66f));
            DrawRectOutline(strip, 1.1f, new Color(0.25f, 0.78f, 0.95f, 0.42f));
            DrawLine(new Vector2(cx, topY - 2f), new Vector2(cx, topY + 5f), 2.0f, new Color(1f, 0.86f, 0.30f, 0.95f));

            float yaw = NormalizeDegrees(_game.ShipYaw);
            for (int deg = 0; deg < 360; deg += 15)
            {
                float delta = Mathf.DeltaAngle(yaw, deg);
                if (Mathf.Abs(delta) > 75f)
                {
                    continue;
                }

                float x = cx + (delta / 75f) * (halfW - 12f);
                bool major = (deg % 45) == 0;
                DrawLine(
                    new Vector2(x, topY + (major ? 14f : 17f)),
                    new Vector2(x, topY + 21f),
                    major ? 1.5f : 1.0f,
                    new Color(0.55f, 0.88f, 0.98f, major ? 0.75f : 0.40f));
            }

            Vector3 ownPos = _game.OwnPosition;
            for (int i = 0; i < Landmarks.Length; i++)
            {
                Vector3 to = Landmarks[i].Pos - ownPos;
                float bearing = NormalizeDegrees(Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg);
                float delta = Mathf.DeltaAngle(yaw, bearing);
                if (Mathf.Abs(delta) <= 74f)
                {
                    float x = cx + (delta / 75f) * (halfW - 12f);
                    DrawDiamond(new Vector2(x, topY + 7f), 3.6f, 1.5f, Landmarks[i].Col);
                }
            }
        }

        private void DrawEnemyIndicatorsGl(Vector2 center)
        {
            Camera cam = _game.MainCamera;
            if (cam == null)
            {
                return;
            }

            IReadOnlyList<SpaceArenaGame.EnemyContact> enemies = _game.ActiveEnemies;
            float w = Vw;
            float h = Vh;
            float padX = 56f;
            float padY = _game.IsCockpitCamera ? 165f : 64f;
            float boltSpeed = Mathf.Max(_game.PlayerEffectiveBoltSpeed, 1f);

            for (int i = 0; i < enemies.Count; i++)
            {
                SpaceArenaGame.EnemyContact e = enemies[i];
                Vector3 sp = cam.WorldToScreenPoint(e.Position);
                Vector2 guiPos = new Vector2(sp.x / _uiScale, h - sp.y / _uiScale);
                bool onScreen = sp.z > 0.5f
                    && guiPos.x >= 32f && guiPos.x <= w - 32f
                    && guiPos.y >= 42f && guiPos.y <= h - (_game.IsCockpitCamera ? 190f : 42f);

                Color baseCol = e.IsLocked
                    ? new Color(0.28f, 1.00f, 0.76f, 0.98f)
                    : (e.IsPrimary
                        ? new Color(1.00f, 0.84f, 0.24f, 0.96f)
                        : (e.IsBot ? new Color(1.00f, 0.44f, 0.24f, 0.88f) : new Color(1.00f, 0.26f, 0.40f, 0.92f)));

                if (onScreen)
                {
                    float r = e.IsLocked ? 17f : (e.IsPrimary ? 15f : 12f);
                    DrawDiamond(guiPos, r, (e.IsLocked || e.IsPrimary) ? 2.1f : 1.5f, baseCol);

                    if (e.IsLocked)
                    {
                        DrawCornerBrackets(guiPos, r + 5f, 6f, 2.0f, baseCol);
                    }

                    // FreeSpace 2 aspect-seeking missile converging diamond + cardinal lock ticks
                    if (e.Id != 0 && e.Id == _game.MissileLockTargetId)
                    {
                        float lockR = Mathf.Lerp(56f, 22f, _game.MissileLockProgress);
                        Color mslCol = _game.IsMissileLocked
                            ? new Color(1.0f, 0.22f, 0.20f, 0.96f)
                            : new Color(1.0f, 0.78f, 0.18f, 0.88f);
                        DrawDiamond(guiPos, lockR, _game.IsMissileLocked ? 2.4f : 1.8f, mslCol);
                        if (_game.IsMissileLocked)
                        {
                            float innerR = lockR * 0.58f;
                            float outerR = lockR + 5f;
                            DrawLine(guiPos + new Vector2(0f, -outerR), guiPos + new Vector2(0f, -innerR), 2.2f, mslCol);
                            DrawLine(guiPos + new Vector2(0f, outerR), guiPos + new Vector2(0f, innerR), 2.2f, mslCol);
                            DrawLine(guiPos + new Vector2(-outerR, 0f), guiPos + new Vector2(-innerR, 0f), 2.2f, mslCol);
                            DrawLine(guiPos + new Vector2(outerR, 0f), guiPos + new Vector2(innerR, 0f), 2.2f, mslCol);
                        }
                    }

                    if (e.IsPrimary)
                    {
                        // Predictive gunnery lead pip
                        float dist = Vector3.Distance(_game.OwnPosition, e.Position);
                        Vector3 leadWorld = e.Position + e.Velocity * (dist / boltSpeed);
                        Vector3 lsp = cam.WorldToScreenPoint(leadWorld);
                        if (lsp.z > 0.5f)
                        {
                            Vector2 leadGui = new Vector2(lsp.x / _uiScale, h - lsp.y / _uiScale);
                            Color leadCol = e.IsLocked
                                ? new Color(0.36f, 1.00f, 0.82f, 0.95f)
                                : new Color(1.0f, 0.92f, 0.36f, 0.92f);
                            DrawDashedLine(guiPos, leadGui, 6f, 4f, 1.3f, new Color(leadCol.r, leadCol.g, leadCol.b, 0.55f));
                            DrawArc(leadGui, 8.5f, 0f, Mathf.PI * 2f, 20, 1.7f, leadCol);
                            DrawRect(new Rect(leadGui.x - 1.5f, leadGui.y - 1.5f, 3f, 3f), Color.white);
                        }
                    }

                    // Dual mini Shield (cyan) + Hull bar above diamond
                    float shdFrac = Mathf.Clamp01(e.Shield / Mathf.Max(e.MaxShield, 1f));
                    Rect shdRect = new Rect(guiPos.x - 16f, guiPos.y - r - 14f, 32f, 3.5f);
                    DrawRect(shdRect, new Color(0.05f, 0.08f, 0.14f, 0.85f));
                    if (shdFrac > 0.01f)
                    {
                        DrawRect(new Rect(shdRect.x, shdRect.y, shdRect.width * shdFrac, shdRect.height), new Color(0.28f, 0.90f, 1.00f, 0.96f));
                    }

                    float hpFrac = Mathf.Clamp01(e.Hp / Mathf.Max(e.MaxHp, 1f));
                    Rect hpRect = new Rect(guiPos.x - 16f, guiPos.y - r - 9f, 32f, 4f);
                    DrawRect(hpRect, new Color(0.05f, 0.08f, 0.14f, 0.85f));
                    Color hpCol = hpFrac > 0.5f
                        ? new Color(0.25f, 0.96f, 0.58f, 0.95f)
                        : new Color(1.0f, 0.34f, 0.28f, 0.95f);
                    DrawRect(new Rect(hpRect.x, hpRect.y, hpRect.width * hpFrac, hpRect.height), hpCol);
                }
                else
                {
                    Vector3 camLocal = cam.transform.InverseTransformPoint(e.Position);
                    Vector2 dir = ComputeOffscreenDirection(camLocal);
                    float rx = w * 0.5f - padX;
                    float ry = h * 0.5f - padY;
                    Vector2 edge = center + new Vector2(dir.x * rx, dir.y * ry);
                    Vector2 perp = new Vector2(-dir.y, dir.x);

                    Vector2 tip = edge + dir * 9f;
                    Vector2 left = edge - dir * 6f + perp * 7f;
                    Vector2 right = edge - dir * 6f - perp * 7f;
                    DrawLine(tip, left, 2.2f, baseCol);
                    DrawLine(tip, right, 2.2f, baseCol);
                    if (e.IsPrimary)
                    {
                        DrawLine(left, right, 1.6f, baseCol);
                    }
                }
            }
        }

        // =====================================================================
        // 3-MFD Cockpit Canopy & Dashboard ('V')
        // =====================================================================

        private void DrawCockpitGl()
        {
            float w = Vw;
            float h = Vh;

            Color frameDark = new Color(0.05f, 0.08f, 0.13f, 0.96f);
            Color strutDark = new Color(0.07f, 0.11f, 0.17f, 0.95f);
            Color rimCyan = _game.DamageFlash > 0.05f
                ? Color.Lerp(new Color(0.28f, 0.86f, 1.0f, 0.65f), new Color(1.0f, 0.22f, 0.26f, 0.92f), _game.DamageFlash)
                : new Color(0.28f, 0.86f, 1.0f, 0.65f);

            // Top canopy header bar + angled cockpit struts
            DrawPoly(new[]
            {
                new Vector2(0f, 0f),
                new Vector2(w, 0f),
                new Vector2(w * 0.86f, h * 0.085f),
                new Vector2(w * 0.14f, h * 0.085f),
            }, new Color(0.04f, 0.07f, 0.12f, 0.88f));

            // Left outer & inner struts
            DrawLine(new Vector2(w * 0.14f, h * 0.085f), new Vector2(w * 0.04f, h * 0.74f), 18f, strutDark);
            DrawLine(new Vector2(w * 0.14f, h * 0.085f), new Vector2(w * 0.04f, h * 0.74f), 2.0f, rimCyan);
            DrawLine(new Vector2(w * 0.27f, h * 0.085f), new Vector2(w * 0.20f, h * 0.73f), 9f, strutDark);
            DrawLine(new Vector2(w * 0.27f, h * 0.085f), new Vector2(w * 0.20f, h * 0.73f), 1.5f, rimCyan);

            // Right outer & inner struts
            DrawLine(new Vector2(w * 0.86f, h * 0.085f), new Vector2(w * 0.96f, h * 0.74f), 18f, strutDark);
            DrawLine(new Vector2(w * 0.86f, h * 0.085f), new Vector2(w * 0.96f, h * 0.74f), 2.0f, rimCyan);
            DrawLine(new Vector2(w * 0.73f, h * 0.085f), new Vector2(w * 0.80f, h * 0.73f), 9f, strutDark);
            DrawLine(new Vector2(w * 0.73f, h * 0.085f), new Vector2(w * 0.80f, h * 0.73f), 1.5f, rimCyan);

            // Lower armored dashboard cowling
            float dashTop = h * 0.73f;
            DrawPoly(new[]
            {
                new Vector2(0f, h * 0.76f),
                new Vector2(w * 0.18f, dashTop),
                new Vector2(w * 0.82f, dashTop),
                new Vector2(w, h * 0.76f),
                new Vector2(w, h),
                new Vector2(0f, h),
            }, frameDark);

            DrawLine(new Vector2(0f, h * 0.76f), new Vector2(w * 0.18f, dashTop), 2.4f, rimCyan);
            DrawLine(new Vector2(w * 0.18f, dashTop), new Vector2(w * 0.82f, dashTop), 2.4f, rimCyan);
            DrawLine(new Vector2(w * 0.82f, dashTop), new Vector2(w, h * 0.76f), 2.4f, rimCyan);

            GetMfdRects(out Rect leftMfd, out Rect centerMfd, out Rect rightMfd);
            Color mfdBg = new Color(0.02f, 0.05f, 0.09f, 0.96f);
            Color mfdBorder = new Color(0.24f, 0.78f, 0.96f, 0.62f);

            DrawRect(leftMfd, mfdBg);
            DrawRectOutline(leftMfd, 1.5f, mfdBorder);
            DrawRect(centerMfd, mfdBg);
            DrawRectOutline(centerMfd, 1.6f, mfdBorder);
            DrawRect(rightMfd, mfdBg);
            DrawRectOutline(rightMfd, 1.5f, mfdBorder);

            DrawLeftMfdGl(leftMfd);
            DrawCenterRadarMfdGl(centerMfd);
            DrawRightMfdGl(rightMfd);
        }

        private void GetMfdRects(out Rect left, out Rect center, out Rect right)
        {
            float w = Vw;
            float h = Vh;
            float mfdH = Mathf.Clamp(h * 0.22f, 138f, 210f);
            float y = h - mfdH - 12f;
            float totalW = Mathf.Min(w - 64f, 980f);
            float startX = (w - totalW) * 0.5f;
            float sideW = totalW * 0.30f;
            float midW = totalW * 0.36f;
            float gap = (totalW - sideW * 2f - midW) * 0.5f;

            left = new Rect(startX, y, sideW, mfdH);
            center = new Rect(startX + sideW + gap, y, midW, mfdH);
            right = new Rect(startX + sideW + midW + gap * 2f, y, sideW, mfdH);
        }

        private void DrawLeftMfdGl(Rect r)
        {
            const int segs = 12;
            float barX = r.x + 12f;
            float segW = (r.width * 0.54f - (segs - 1) * 3f) / segs;

            // 12-segment Energy Shield bar
            float shdY = r.y + 24f;
            float shdFrac = Mathf.Clamp01(_game.LocalShield / SpaceArenaGame.PlayerMaxShield);
            int litShd = _game.LocalShield > 0.5f ? Mathf.CeilToInt(shdFrac * segs) : 0;
            for (int i = 0; i < segs; i++)
            {
                Color sc = i < litShd
                    ? (shdFrac > 0.30f ? new Color(0.28f, 0.90f, 1.00f, 0.96f) : new Color(0.45f, 0.68f, 1.00f, 0.94f))
                    : new Color(0.08f, 0.14f, 0.22f, 0.85f);
                DrawRect(new Rect(barX + i * (segW + 3f), shdY, segW, 10f), sc);
            }

            // 12-segment Hull Integrity bar
            float barY = r.y + 56f;
            float hullFrac = Mathf.Clamp01(_game.LocalHull / SpaceArenaGame.PlayerMaxHp);
            int litSegs = Mathf.CeilToInt(hullFrac * segs);

            for (int i = 0; i < segs; i++)
            {
                Color c = i < litSegs
                    ? (hullFrac > 0.55f
                        ? new Color(0.24f, 0.96f, 0.62f, 0.95f)
                        : (hullFrac > 0.28f ? new Color(1f, 0.78f, 0.22f, 0.95f) : new Color(1f, 0.24f, 0.30f, 0.95f)))
                    : new Color(0.09f, 0.15f, 0.22f, 0.85f);
                DrawRect(new Rect(barX + i * (segW + 3f), barY, segW, 10f), c);
            }

            // Signed Throttle / Boost bar
            Rect thrBg = new Rect(barX, r.y + 89f, r.width * 0.54f, 10f);
            DrawRect(thrBg, new Color(0.08f, 0.14f, 0.22f, 0.9f));
            float zeroX = thrBg.x + thrBg.width * 0.28f;
            DrawLine(new Vector2(zeroX, thrBg.y - 2f), new Vector2(zeroX, thrBg.yMax + 2f), 1.4f, Color.white);
            float thr = _game.EffectiveThrottle;
            if (thr >= 0f)
            {
                float fw = (thrBg.xMax - zeroX) * Mathf.Clamp01(thr);
                Color tc = _game.IsBoosting ? new Color(1f, 0.80f, 0.24f, 0.95f) : new Color(0.32f, 0.90f, 1f, 0.95f);
                DrawRect(new Rect(zeroX, thrBg.y + 1f, fw, thrBg.height - 2f), tc);
            }
            else
            {
                float rw = (zeroX - thrBg.x) * Mathf.Clamp01(-thr / 0.4f);
                DrawRect(new Rect(zeroX - rw, thrBg.y + 1f, rw, thrBg.height - 2f), new Color(1f, 0.46f, 0.26f, 0.95f));
            }

            // 360-degree Artificial Horizon / Roll Indicator on right side of Left MFD (GL Y-down pixel matrix)
            Vector2 attCenter = new Vector2(r.xMax - r.height * 0.36f - 8f, r.y + r.height * 0.56f);
            float attR = Mathf.Min(r.height * 0.33f, r.width * 0.20f);
            DrawArc(attCenter, attR, 0f, Mathf.PI * 2f, 24, 1.5f, new Color(0.30f, 0.84f, 0.98f, 0.72f));

            float theta = _game.ShipRoll * Mathf.Deg2Rad;
            Vector2 rightAxis = new Vector2(Mathf.Cos(theta), Mathf.Sin(theta));
            Vector2 skyUpScreen = new Vector2(Mathf.Sin(theta), -Mathf.Cos(theta));
            float pitchOff = Mathf.Clamp(_game.ShipPitch / 75f, -0.65f, 0.65f) * attR;
            Vector2 hMid = attCenter + skyUpScreen * pitchOff;
            DrawLine(hMid - rightAxis * (attR * 0.78f), hMid + rightAxis * (attR * 0.78f), 1.8f, new Color(0.36f, 0.98f, 0.78f, 0.92f));
            DrawLine(attCenter + new Vector2(-10f, 0f), attCenter + new Vector2(-3f, 0f), 2.0f, Color.white);
            DrawLine(attCenter + new Vector2(3f, 0f), attCenter + new Vector2(10f, 0f), 2.0f, Color.white);
        }

        private void DrawCenterRadarMfdGl(Rect r)
        {
            Vector2 rc = new Vector2(r.center.x, r.y + r.height * 0.54f);
            float rx = Mathf.Min(r.width * 0.40f, 118f);
            float ry = rx * 0.58f;
            Color gridCol = new Color(0.24f, 0.78f, 0.94f, 0.42f);

            DrawEllipse(rc, rx, ry, 32, 1.5f, new Color(0.30f, 0.88f, 1.0f, 0.75f));
            DrawEllipse(rc, rx * 0.5f, ry * 0.5f, 24, 1.1f, gridCol);
            DrawLine(new Vector2(rc.x - rx, rc.y), new Vector2(rc.x + rx, rc.y), 1.0f, gridCol);
            DrawLine(new Vector2(rc.x, rc.y - ry), new Vector2(rc.x, rc.y + ry), 1.0f, gridCol);

            // Forward 45-degree sensor cone
            DrawLine(rc, rc + new Vector2(-rx * 0.68f, -ry * 0.72f), 1.2f, new Color(0.38f, 0.96f, 1f, 0.35f));
            DrawLine(rc, rc + new Vector2(rx * 0.68f, -ry * 0.72f), 1.2f, new Color(0.38f, 0.96f, 1f, 0.35f));

            // Own ship marker
            DrawPoly(new[]
            {
                rc + new Vector2(0f, -5f),
                rc + new Vector2(4f, 4f),
                rc + new Vector2(-4f, 4f),
            }, new Color(0.42f, 1.0f, 0.92f, 0.98f));

            const float radarRange = 600f;
            Quaternion invYaw = Quaternion.Inverse(_game.HeadingRotation);
            Vector3 ownPos = _game.OwnPosition;
            IReadOnlyList<SpaceArenaGame.EnemyContact> enemies = _game.ActiveEnemies;

            for (int i = 0; i < enemies.Count; i++)
            {
                SpaceArenaGame.EnemyContact e = enemies[i];
                Vector3 rel = invYaw * (e.Position - ownPos);
                Vector2 norm = new Vector2(rel.x / radarRange, -rel.z / radarRange);
                if (norm.magnitude > 1f)
                {
                    norm.Normalize();
                }

                Vector2 basePt = rc + new Vector2(norm.x * (rx - 5f), norm.y * (ry - 4f));
                float elev = -Mathf.Clamp(rel.y / 180f, -1f, 1f) * 16f;
                Vector2 blipPt = basePt + new Vector2(0f, elev);

                Color c = e.IsLocked
                    ? new Color(0.28f, 1.0f, 0.76f, 0.98f)
                    : (e.IsPrimary
                        ? new Color(1.0f, 0.86f, 0.24f, 0.98f)
                        : new Color(1.0f, 0.34f, 0.32f, 0.92f));

                DrawLine(basePt, blipPt, 1.2f, new Color(c.r, c.g, c.b, 0.55f));
                DrawRect(new Rect(blipPt.x - 2.5f, blipPt.y - 2.5f, 5f, 5f), c);
                if (e.IsLocked || e.IsPrimary)
                {
                    DrawDiamond(blipPt, e.IsLocked ? 7.5f : 6.5f, 1.5f, c);
                }
            }
        }

        private void DrawRightMfdGl(Rect r)
        {
            // Weapon heat / cooldown bar
            Rect wpnBar = new Rect(r.x + 12f, r.y + r.height - 46f, r.width - 24f, 10f);
            DrawRect(wpnBar, new Color(0.08f, 0.14f, 0.22f, 0.92f));
            float readyFrac = 1f - Mathf.Clamp01(_game.FireCooldownRemaining / SpaceArenaGame.BaseFireCooldown);
            Color wpnCol = _game.OverdriveTimer > 0f
                ? new Color(1.0f, 0.84f, 0.24f, 0.96f)
                : (_game.WeaponFlashTimer > 0f
                    ? new Color(0.45f, 1.0f, 0.88f, 0.98f)
                    : new Color(0.28f, 0.86f, 1.0f, 0.92f));
            DrawRect(new Rect(wpnBar.x + 1f, wpnBar.y + 1f, (wpnBar.width - 2f) * readyFrac, wpnBar.height - 2f), wpnCol);
        }

        // =====================================================================
        // Flight & Cockpit Text Labels (IMGUI)
        // =====================================================================

        private void DrawFlightHudLabels(PopgunClient client)
        {
            float w = Vw;
            float h = Vh;
            float cx = w * 0.5f;
            float cy = h * 0.5f;

            string overdriveTag = _game.OverdriveTimer > 0f ? $"   |   OVERDRIVE {_game.OverdriveTimer:0.0}s" : string.Empty;
            string matchTag = _game.IsMatchingSpeed ? "   |   MATCH SPD" : string.Empty;
            GUI.Label(
                SRect(14f, 6f, w * 0.58f, 22f),
                $"PILOT #{client.PlayerId}   |   K/D {_game.Kills}/{_game.Deaths}   |   SPD {_game.LocalSpeed:0} m/s   |   CONTACTS {_game.ActiveEnemies.Count}{matchTag}{overdriveTag}",
                _hudSmallLeft);

            GUI.Label(
                SRect(w * 0.44f, 6f, w * 0.56f - 14f, 22f),
                $"[V] {_game.CameraModeLabel}   [T/Tab] Target   [G/MMB] Missile   [M] Match Spd   [F3] Telemetry   [ESC] Menu",
                _hudSmallRight);

            // Compass cardinal & landmark labels
            float yaw = NormalizeDegrees(_game.ShipYaw);
            for (int i = 0; i < Cardinals.Length; i++)
            {
                float delta = Mathf.DeltaAngle(yaw, Cardinals[i].Deg);
                if (Mathf.Abs(delta) <= 72f)
                {
                    float x = cx + (delta / 75f) * 183f;
                    GUI.Label(SRect(x - 16f, 38f, 32f, 18f), Cardinals[i].Label, _hudTinyCenter);
                }
            }

            // Chase-mode bottom-left labels
            if (!_game.IsCockpitCamera && !_game.IsPlayerDead)
            {
                Rect p = new Rect(16f, h - 104f, 264f, 88f);
                GUI.Label(SRect(p.x + 10f, p.y + 8f, 64f, 18f), $"SHLD {_game.LocalShield:0}", _mfdHeaderStyle);
                GUI.Label(SRect(p.x + 10f, p.y + 27f, 64f, 18f), $"HULL {_game.LocalHull:0}", _mfdHeaderStyle);
                string thrText = _game.IsBoosting
                    ? "BOOST"
                    : (_game.IsMatchingSpeed ? "MATCH" : $"THR {_game.EffectiveThrottle * 100f:0}%");
                GUI.Label(SRect(p.x + 10f, p.y + 47f, 64f, 18f), thrText, _mfdHeaderStyle);
                GUI.Label(
                    SRect(p.x + 10f, p.y + 66f, 246f, 18f),
                    $"{SpaceArenaGame.PlayerShipLabels[_game.PlayerShipChoice]}",
                    _mfdHeaderStyle);
            }

            // Enemy distance tags
            Camera cam = _game.MainCamera;
            if (cam != null && !_game.IsPlayerDead)
            {
                IReadOnlyList<SpaceArenaGame.EnemyContact> enemies = _game.ActiveEnemies;
                for (int i = 0; i < enemies.Count; i++)
                {
                    SpaceArenaGame.EnemyContact e = enemies[i];
                    Vector3 sp = cam.WorldToScreenPoint(e.Position);
                    if (sp.z <= 0.5f)
                    {
                        continue;
                    }

                    float sx = sp.x / _uiScale;
                    float sy = h - sp.y / _uiScale;
                    if (sx >= 32f && sx <= w - 32f && sy >= 42f && sy <= h - (_game.IsCockpitCamera ? 190f : 42f))
                    {
                        float r = e.IsLocked ? 21f : (e.IsPrimary ? 18f : 13f);
                        string prefix = e.IsLocked ? "LOCK " : (e.IsPrimary ? "TGT " : string.Empty);
                        GUI.Label(SRect(sx - 48f, sy + r, 96f, 18f), $"{prefix}{sp.z:0}m", _hudTinyCenter);

                        if (e.Id != 0 && e.Id == _game.MissileLockTargetId)
                        {
                            float lockR = Mathf.Lerp(56f, 22f, _game.MissileLockProgress);
                            Color prev = _hudTinyCenter.normal.textColor;
                            _hudTinyCenter.normal.textColor = _game.IsMissileLocked
                                ? new Color(1.0f, 0.28f, 0.24f)
                                : new Color(1.0f, 0.80f, 0.20f);
                            string mslTag = _game.IsMissileLocked
                                ? "LOCK [G/MMB]"
                                : $"ACQ {_game.MissileLockProgress * 100f:0}%";
                            float mslTagY = Mathf.Max(4f, sy - Mathf.Max(lockR + 20f, r + 32f));
                            GUI.Label(SRect(sx - 58f, mslTagY, 116f, 16f), mslTag, _hudTinyCenter);
                            _hudTinyCenter.normal.textColor = prev;
                        }
                    }
                }
            }

            // Central aspect-seeking missile readout directly below VJoy ring (matching Godot flight_hud.gd)
            if (!_game.IsPlayerDead)
            {
                float maxMslY = _game.IsCockpitCamera ? (h - Mathf.Clamp(h * 0.22f, 138f, 210f) - 34f) : (h - 32f);
                float mslY = Mathf.Min(cy + SpaceArenaGame.VJoyMaxRadius + 16f, maxMslY);
                Color prevMsl = _hudSmallCenter.normal.textColor;
                string mslStatus;
                if (_game.MissileReloadRemaining > 0f)
                {
                    _hudSmallCenter.normal.textColor = new Color(1.0f, 0.62f, 0.26f);
                    mslStatus = $"MSL RELOAD {_game.MissileReloadRemaining:0.0}s";
                }
                else if (_game.MissileCooldownRemaining > 0f)
                {
                    _hudSmallCenter.normal.textColor = new Color(0.75f, 0.88f, 1.0f);
                    mslStatus = $"MSL {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo} · CYCLING";
                }
                else if (_game.IsMissileLocked)
                {
                    _hudSmallCenter.normal.textColor = new Color(1.0f, 0.28f, 0.24f);
                    mslStatus = $"MSL {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo} · LOCKED [G / MMB]";
                }
                else if (_game.MissileLockTargetId != 0)
                {
                    _hudSmallCenter.normal.textColor = new Color(1.0f, 0.80f, 0.22f);
                    mslStatus = $"MSL {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo} · ACQUIRING {_game.MissileLockProgress * 100f:0}%";
                }
                else
                {
                    _hudSmallCenter.normal.textColor = new Color(0.55f, 0.88f, 0.98f);
                    mslStatus = $"MSL {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo} · SEEKER STANDBY [G / MMB]";
                }

                GUI.Label(SRect(cx - 190f, mslY, 380f, 20f), mslStatus, _hudSmallCenter);
                _hudSmallCenter.normal.textColor = prevMsl;
            }

            // Status & alert banners
            if (_game.IsPlayerDead)
            {
                Color prev = _hudBannerStyle.normal.textColor;
                _hudBannerStyle.normal.textColor = new Color(1.0f, 0.36f, 0.38f);
                GUI.Label(
                    SRect(cx - 220f, cy - 24f, 440f, 48f),
                    $"SHIP DESTROYED — RESPAWNING IN {_game.PlayerRespawnTimer:0.0}s",
                    _hudBannerStyle);
                _hudBannerStyle.normal.textColor = prev;
                return;
            }

            if (!_menuOpen && Cursor.lockState != CursorLockMode.Locked)
            {
                GUI.Label(
                    SRect(cx - 220f, 70f, 440f, 24f),
                    "CLICK VIEWPORT TO CAPTURE MOUSE  |  RMB CENTERS AIM",
                    _hudSmallCenter);
            }

            if (_game.IsOutOfBounds)
            {
                Color prev = _hudBannerStyle.normal.textColor;
                _hudBannerStyle.normal.textColor = new Color(1.0f, 0.30f, 0.32f);
                GUI.Label(
                    SRect(cx - 260f, 96f, 520f, 28f),
                    $"WARNING: SECTOR BOUNDARY — RETURN IMMEDIATELY ({_game.OobWarningSeconds:0.0}s)",
                    _hudBannerStyle);
                _hudBannerStyle.normal.textColor = prev;
            }
            else if (_game.BannerTimer > 0f)
            {
                Color prev = _hudBannerStyle.normal.textColor;
                _hudBannerStyle.normal.textColor = _game.BannerIsRepair
                    ? new Color(0.32f, 1.0f, 0.68f)
                    : new Color(1.0f, 0.86f, 0.28f);
                GUI.Label(SRect(cx - 260f, 96f, 520f, 28f), _game.BannerText, _hudBannerStyle);
                _hudBannerStyle.normal.textColor = prev;
            }
        }

        private void DrawCockpitLabels()
        {
            GetMfdRects(out Rect left, out Rect center, out Rect right);

            // Left MFD labels
            string shdLabel = _game.LocalShield > 0.5f ? $"SHIELD  {_game.LocalShield:0}%" : "SHIELD  DOWN";
            GUI.Label(SRect(left.x + 12f, left.y + 6f, 176f, 18f), shdLabel, _mfdHeaderStyle);
            GUI.Label(SRect(left.x + 12f, left.y + 38f, 176f, 18f), $"HULL  {_game.LocalHull:0}%", _mfdHeaderStyle);
            string thrMode = _game.IsBoosting
                ? "AFTERBURNER"
                : (_game.IsMatchingSpeed
                    ? $"MATCH SPD {_game.EffectiveThrottle * 100f:0}%"
                    : $"THRUST {_game.EffectiveThrottle * 100f:0}%");
            GUI.Label(SRect(left.x + 12f, left.y + 70f, 176f, 18f), thrMode, _mfdHeaderStyle);
            GUI.Label(
                SRect(left.x + 12f, left.yMax - 24f, left.width * 0.58f, 18f),
                $"PITCH {_game.ShipPitch:0}°  ROLL {Mathf.DeltaAngle(0f, _game.ShipRoll):0}°",
                _mfdHeaderStyle);
            GUI.Label(SRect(left.xMax - 84f, left.y + 6f, 76f, 18f), "ATTITUDE", _mfdHeaderStyle);

            // Center Radar MFD labels
            GUI.Label(SRect(center.x + 12f, center.y + 6f, 190f, 18f), "PROXIMITY RADAR (600m)", _mfdHeaderStyle);
            string boostBadge = _game.IsBoosting
                ? "  [BOOST]"
                : (_game.IsMatchingSpeed ? "  [MATCH]" : string.Empty);
            GUI.Label(
                SRect(center.x + 10f, center.yMax - 24f, center.width - 20f, 22f),
                $"SPD {_game.LocalSpeed:0.0} m/s{boostBadge}",
                _mfdValueStyle);

            // Right Tactical MFD labels
            GUI.Label(SRect(right.x + 12f, right.y + 6f, 190f, 18f), "TACTICAL & WEAPONS", _mfdHeaderStyle);

            SpaceArenaGame.EnemyContact? primary = null;
            IReadOnlyList<SpaceArenaGame.EnemyContact> enemies = _game.ActiveEnemies;
            for (int i = 0; i < enemies.Count; i++)
            {
                if (enemies[i].IsPrimary)
                {
                    primary = enemies[i];
                    break;
                }
            }

            if (primary.HasValue)
            {
                SpaceArenaGame.EnemyContact p = primary.Value;
                float dist = Vector3.Distance(_game.OwnPosition, p.Position);
                string kind = p.IsBot ? "BOT" : "PILOT";
                string labelPrefix = p.IsLocked ? "LOCKED" : "RETICLE";
                GUI.Label(
                    SRect(right.x + 12f, right.y + 28f, right.width - 24f, 18f),
                    $"{labelPrefix}: {kind} #{p.Owner} ({dist:0}m)",
                    _hudSmallLeft);
                GUI.Label(
                    SRect(right.x + 12f, right.y + 46f, right.width - 24f, 18f),
                    $"SHLD {p.Shield:0}%  |  HULL {p.Hp:0}%  |  {p.Velocity.magnitude:0} m/s",
                    _mfdHeaderStyle);
            }
            else
            {
                GUI.Label(
                    SRect(right.x + 12f, right.y + 32f, right.width - 24f, 18f),
                    "NO TARGET LOCK ([T] / [TAB])",
                    _mfdHeaderStyle);
            }

            string wpnState = _game.OverdriveTimer > 0f
                ? $"TWIN PULSE: OVERDRIVE 2X ({_game.OverdriveTimer:0.0}s)"
                : (_game.WeaponFlashTimer > 0f ? "TWIN PULSE: FIRING" : "TWIN PULSE: READY");
            GUI.Label(SRect(right.x + 12f, right.yMax - 84f, right.width - 24f, 18f), wpnState, _mfdHeaderStyle);

            string mslMfd = _game.MissileReloadRemaining > 0f
                ? $"SEEKER MSL: RELOAD {_game.MissileReloadRemaining:0.0}s"
                : (_game.IsMissileLocked
                    ? $"SEEKER MSL: {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo} LOCKED"
                    : (_game.MissileLockTargetId != 0
                        ? $"SEEKER MSL: ACQ {_game.MissileLockProgress * 100f:0}%"
                        : $"SEEKER MSL: {_game.MissileAmmo}/{SpaceArenaGame.MissileMaxAmmo}"));
            Color prevMfdCol = _mfdHeaderStyle.normal.textColor;
            _mfdHeaderStyle.normal.textColor = _game.IsMissileLocked
                ? new Color(1.0f, 0.28f, 0.24f)
                : ((_game.MissileReloadRemaining > 0f || _game.MissileLockTargetId != 0)
                    ? new Color(1.0f, 0.78f, 0.24f)
                    : prevMfdCol);
            GUI.Label(SRect(right.x + 12f, right.yMax - 66f, right.width - 24f, 18f), mslMfd, _mfdHeaderStyle);
            _mfdHeaderStyle.normal.textColor = prevMfdCol;
            GUI.Label(
                SRect(right.x + 12f, right.yMax - 28f, right.width - 24f, 20f),
                $"KILLS: {_game.Kills}     DEATHS: {_game.Deaths}",
                _hudSmallLeft);
        }

        // =====================================================================
        // 1:1 Godot-Parity Menu & F3/`~` Engine Telemetry Overlay
        // =====================================================================

        private void DrawLobbyMenu(PopgunClient client)
        {
            float w = Vw;
            float h = Vh;
            float width = Mathf.Min(510f, w - 32f);
            float height = Mathf.Min(740f, h - 24f);
            Rect box = new Rect((w - width) * 0.5f, (h - height) * 0.5f, width, height);

            GUI.Box(SRect(box), GUIContent.none, _cardStyle);
            if (Event.current.type == EventType.Repaint && _glMat != null)
            {
                GL.PushMatrix();
                _glMat.SetPass(0);
                GL.LoadPixelMatrix(0f, w, h, 0f);
                DrawRectOutline(box, 2.0f, new Color(0.20f, 0.90f, 1.0f, 0.85f));
                GL.PopMatrix();
            }

            float innerX = box.x + 24f;
            float innerW = box.width - 48f;
            float hasErrH = string.IsNullOrEmpty(_errorBanner) ? 0f : 24f;
            float headerH = 42f + hasErrH;
            float footerH = 92f;

            // Header
            GUILayout.BeginArea(SRect(innerX, box.y + 18f, innerW, headerH));
            GUILayout.Label("POPGUN MULTIPLAYER DEMO", _titleStyle, GUILayout.Height(SVal(32f)));
            if (!string.IsNullOrEmpty(_errorBanner))
            {
                GUILayout.Space(SVal(2f));
                GUILayout.Label(_errorBanner, _errorStyle, GUILayout.Height(SVal(20f)));
            }
            GUILayout.EndArea();

            // Scrollable body matching godot/addons/popgun/demo/demo.gd section-for-section
            Rect scrollOuter = SRect(innerX, box.y + 20f + headerH, innerW, box.height - headerH - footerH - 32f);
            _menuScroll = GUI.BeginScrollView(scrollOuter, _menuScroll, new Rect(0f, 0f, scrollOuter.width - SVal(16f), SVal(690f)));
            GUILayout.BeginArea(new Rect(0f, 0f, scrollOuter.width - SVal(18f), SVal(920f)));

            // Pilot Name
            GUILayout.Label("Pilot Name", _fieldCaptionStyle);
            string nextName = GUILayout.TextField(_playerName, 24, _fieldStyle, GUILayout.Height(SVal(32f)));
            if (nextName != _playerName)
            {
                _playerName = nextName;
                PlayerPrefs.SetString("SpaceArena.PlayerName", _playerName);
            }

            GUILayout.Space(SVal(6f));
            // Ship Class
            GUILayout.Label("Ship Class", _fieldCaptionStyle);
            int nextShip = DrawDropdown(1, _game.PlayerShipChoice, SpaceArenaGame.PlayerShipLabels);
            if (nextShip != _game.PlayerShipChoice)
            {
                _game.SetPlayerShipChoice(nextShip);
            }

            GUILayout.Space(SVal(6f));
            // Server Address + Connect / Cancel / Disconnect button
            GUILayout.Label("Server Address (Host:Port or IP:Port)", _fieldCaptionStyle);
            GUILayout.BeginHorizontal();
            GUI.enabled = !client.IsConnected && !_connecting;
            string nextAddr = GUILayout.TextField(_serverAddr, _fieldStyle, GUILayout.Height(SVal(34f)), GUILayout.ExpandWidth(true));
            if (nextAddr != _serverAddr)
            {
                _serverAddr = nextAddr;
                PlayerPrefs.SetString("SpaceArena.ServerAddr", _serverAddr);
            }
            GUI.enabled = true;
            GUILayout.Space(SVal(8f));

            string connLabel = client.IsConnected ? "Disconnect" : (_connecting ? "Cancel" : "Connect");
            GUIStyle connBtnStyle = client.IsConnected || _connecting ? _btnStyle : _primaryBtnStyle;
            if (GUILayout.Button(connLabel, connBtnStyle, GUILayout.Width(SVal(115f)), GUILayout.Height(SVal(34f))))
            {
                if (client.IsConnected || _connecting)
                {
                    client.Disconnect();
                    _connecting = false;
                    _errorBanner = string.Empty;
                }
                else
                {
                    string trimmedAddr = (_serverAddr ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(trimmedAddr))
                    {
                        _errorBanner = "Invalid address (use host:port or ip:port)";
                    }
                    else
                    {
                        string callsign = string.IsNullOrWhiteSpace(_playerName) ? "Maverick" : _playerName.Trim();
                        if (_game.ConnectToServer(trimmedAddr, callsign, EffectiveBotCount, (byte)_botDifficulty))
                        {
                            _connecting = true;
                            _errorBanner = string.Empty;
                        }
                        else
                        {
                            _connecting = false;
                            _errorBanner = client.StatusText;
                        }
                    }
                }
            }
            GUILayout.EndHorizontal();

            // ── BOTS (STRESS TEST) ───────────────────────────────────────────
            DrawSectionSeparator();
            DrawSectionHeader("BOTS (STRESS TEST)", new Color(1.0f, 0.35f, 0.75f));

            bool nextBotsEnabled = GUILayout.Toggle(_botsEnabled, " Enable AI Bots", _toggleStyle, GUILayout.Height(SVal(24f)));
            if (nextBotsEnabled != _botsEnabled)
            {
                _botsEnabled = nextBotsEnabled;
                PlayerPrefs.SetInt("SpaceArena.BotsEnabled", _botsEnabled ? 1 : 0);
                _game.SetBotConfig(EffectiveBotCount, (byte)_botDifficulty);
            }

            GUI.enabled = _botsEnabled;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Bot Count:", _labelStyle, GUILayout.Width(SVal(92f)), GUILayout.Height(SVal(26f)));
            int nextBotCount = Mathf.RoundToInt(
                GUILayout.HorizontalSlider(_botCount, 0f, 24f, _sliderStyle, _sliderThumbStyle, GUILayout.ExpandWidth(true), GUILayout.Height(SVal(24f))));
            GUILayout.Label(_botCount.ToString(), _rightValueStyle, GUILayout.Width(SVal(32f)), GUILayout.Height(SVal(26f)));
            GUILayout.EndHorizontal();
            if (nextBotCount != _botCount)
            {
                _botCount = nextBotCount;
                PlayerPrefs.SetInt("SpaceArena.BotCount", _botCount);
                _game.SetBotConfig(EffectiveBotCount, (byte)_botDifficulty);
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Difficulty:", _labelStyle, GUILayout.Width(SVal(92f)), GUILayout.Height(SVal(30f)));
            int nextDiff = DrawDropdown(2, _botDifficulty, DifficultyLabels);
            GUILayout.EndHorizontal();
            if (nextDiff != _botDifficulty)
            {
                _botDifficulty = nextDiff;
                PlayerPrefs.SetInt("SpaceArena.BotDiff", _botDifficulty);
                _game.SetBotConfig(EffectiveBotCount, (byte)_botDifficulty);
            }
            GUI.enabled = true;

            // ── DISPLAY ──────────────────────────────────────────────────────
            DrawSectionSeparator();
            DrawSectionHeader("DISPLAY", new Color(0.18f, 0.95f, 1.0f));

            GUILayout.BeginHorizontal();
            GUILayout.Label("Window Mode:", _labelStyle, GUILayout.Width(SVal(110f)), GUILayout.Height(SVal(30f)));
            int nextWinMode = DrawDropdown(3, _windowMode, WindowModeLabels);
            GUILayout.EndHorizontal();
            if (nextWinMode != _windowMode)
            {
                ApplyWindowMode(nextWinMode);
            }

            GUI.enabled = _windowMode == 0;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Resolution:", _labelStyle, GUILayout.Width(SVal(110f)), GUILayout.Height(SVal(30f)));
            int nextRes = DrawDropdown(4, _resolutionIdx, ResolutionLabels);
            GUILayout.EndHorizontal();
            if (nextRes != _resolutionIdx)
            {
                ApplyResolution(nextRes);
            }
            GUI.enabled = true;

            GUILayout.Space(SVal(4f));
            GUILayout.BeginHorizontal();
            bool nextVsync = GUILayout.Toggle(_vsyncEnabled, " V-Sync", _toggleStyle, GUILayout.Width(SVal(110f)), GUILayout.Height(SVal(24f)));
            if (nextVsync != _vsyncEnabled)
            {
                _vsyncEnabled = nextVsync;
                QualitySettings.vSyncCount = _vsyncEnabled ? 1 : 0;
                PlayerPrefs.SetInt("SpaceArena.VSync", _vsyncEnabled ? 1 : 0);
            }

            bool nextHdr = GUILayout.Toggle(_hdrEnabled, " HDR", _toggleStyle, GUILayout.Width(SVal(92f)), GUILayout.Height(SVal(24f)));
            if (nextHdr != _hdrEnabled)
            {
                _hdrEnabled = nextHdr;
                ApplyHdrSetting(_hdrEnabled);
                PlayerPrefs.SetInt("SpaceArena.Hdr", _hdrEnabled ? 1 : 0);
            }

            bool nextTelemetry = GUILayout.Toggle(_showTelemetry, " Telemetry (F3)", _toggleStyle, GUILayout.ExpandWidth(true), GUILayout.Height(SVal(24f)));
            if (nextTelemetry != _showTelemetry)
            {
                _showTelemetry = nextTelemetry;
            }
            GUILayout.EndHorizontal();

            // ── AUDIO ────────────────────────────────────────────────────────
            DrawSectionSeparator();
            DrawSectionHeader("AUDIO", new Color(0.55f, 0.95f, 0.45f));

            SpaceArenaAudio audio = _game.Audio;
            if (audio != null)
            {
                GUILayout.BeginHorizontal();
                bool nextMusic = GUILayout.Toggle(audio.MusicEnabled, " Music", _toggleStyle, GUILayout.Width(SVal(120f)), GUILayout.Height(SVal(24f)));
                if (nextMusic != audio.MusicEnabled)
                {
                    audio.MusicEnabled = nextMusic;
                }

                bool nextSfx = GUILayout.Toggle(audio.SfxEnabled, " SFX (Lasers / Explosions)", _toggleStyle, GUILayout.ExpandWidth(true), GUILayout.Height(SVal(24f)));
                if (nextSfx != audio.SfxEnabled)
                {
                    audio.SfxEnabled = nextSfx;
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("Volume:", _labelStyle, GUILayout.Width(SVal(92f)), GUILayout.Height(SVal(26f)));
                float rawVol = GUILayout.HorizontalSlider(_volumePercent, 0f, 100f, _sliderStyle, _sliderThumbStyle, GUILayout.ExpandWidth(true), GUILayout.Height(SVal(24f)));
                int snappedVol = Mathf.Clamp(Mathf.RoundToInt(rawVol / 5f) * 5, 0, 100);
                GUILayout.Label($"{_volumePercent}%", _rightValueStyle, GUILayout.Width(SVal(44f)), GUILayout.Height(SVal(26f)));
                GUILayout.EndHorizontal();
                if (snappedVol != _volumePercent)
                {
                    _volumePercent = snappedVol;
                    audio.MasterVolume = _volumePercent / 100f;
                    PlayerPrefs.SetInt("SpaceArena.VolumePct", _volumePercent);
                }
            }

            GUILayout.Space(SVal(4f));
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUILayout.Label("Music by", _creditTextStyle);
            if (GUILayout.Button("Synthaurion", _linkBtnStyle))
            {
                Application.OpenURL("https://soundcloud.com/synthaurion");
            }
            GUILayout.Label("(CC BY-SA / CC BY-NC-SA ·", _creditTextStyle);
            if (GUILayout.Button("Jamendo", _linkBtnStyle))
            {
                Application.OpenURL("https://www.jamendo.com/artist/536932/synthaurion");
            }
            GUILayout.Label(")", _creditTextStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUILayout.Label("3D Ships & SFX:", _creditTextStyle);
            if (GUILayout.Button("Kenney", _linkBtnStyle))
            {
                Application.OpenURL("https://kenney.nl/assets/space-kit");
            }
            GUILayout.Label("(Space Kit &", _creditTextStyle);
            if (GUILayout.Button("Sci-Fi Sounds", _linkBtnStyle))
            {
                Application.OpenURL("https://kenney.nl/assets/sci-fi-sounds");
            }
            GUILayout.Label("· CC0)", _creditTextStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.EndArea();
            GUI.EndScrollView();

            // Footer: status line + Close Menu (Esc) / Quit
            GUILayout.BeginArea(SRect(innerX, box.yMax - footerH - 12f, innerW, footerH));
            GUILayout.Box(GUIContent.none, new GUIStyle { normal = { background = _sepTex } }, GUILayout.ExpandWidth(true), GUILayout.Height(Mathf.Max(1f, SVal(1f))));
            GUILayout.Space(SVal(6f));

            string statusMsg = client.IsConnected
                ? $"Status: Connected (Pilot #{client.PlayerId} · {_serverAddr})"
                : (_connecting ? $"Status: Connecting to {_serverAddr}..." : $"Status: {client.StatusText}");
            GUILayout.Label(statusMsg, _subTitleStyle, GUILayout.Height(SVal(24f)));
            GUILayout.Space(SVal(6f));

            GUILayout.BeginHorizontal();
            GUI.enabled = client.IsConnected;
            if (GUILayout.Button("Close Menu (Esc)", _btnStyle, GUILayout.Height(SVal(36f)), GUILayout.ExpandWidth(true)))
            {
                _menuOpen = false;
                _openDropdownId = 0;
            }
            GUI.enabled = true;
            GUILayout.Space(SVal(12f));
            if (GUILayout.Button("Quit", _btnStyle, GUILayout.Height(SVal(36f)), GUILayout.ExpandWidth(true)))
            {
                Application.Quit();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private int DrawDropdown(int dropdownId, int selectedIndex, string[] options)
        {
            int clamped = Mathf.Clamp(selectedIndex, 0, options.Length - 1);
            bool isOpen = _openDropdownId == dropdownId && GUI.enabled;
            string arrow = isOpen ? "▲" : "▼";

            GUILayout.BeginVertical();
            if (GUILayout.Button($"{options[clamped]}   {arrow}", _dropdownBtnStyle, GUILayout.Height(SVal(30f)), GUILayout.ExpandWidth(true)))
            {
                _openDropdownId = isOpen ? 0 : dropdownId;
            }

            if (isOpen)
            {
                for (int i = 0; i < options.Length; i++)
                {
                    string prefix = i == clamped ? "● " : "   ";
                    if (GUILayout.Button(prefix + options[i], _dropdownItemStyle, GUILayout.Height(SVal(26f)), GUILayout.ExpandWidth(true)))
                    {
                        clamped = i;
                        _openDropdownId = 0;
                    }
                }
            }
            GUILayout.EndVertical();
            return clamped;
        }

        private void DrawSectionSeparator()
        {
            GUILayout.Space(SVal(8f));
            GUILayout.Box(GUIContent.none, new GUIStyle { normal = { background = _sepTex } }, GUILayout.ExpandWidth(true), GUILayout.Height(Mathf.Max(1f, SVal(1f))));
            GUILayout.Space(SVal(4f));
        }

        private void DrawSectionHeader(string title, Color color)
        {
            Color prev = _sectionStyle.normal.textColor;
            _sectionStyle.normal.textColor = color;
            GUILayout.Label(title, _sectionStyle, GUILayout.Height(SVal(20f)));
            _sectionStyle.normal.textColor = prev;
        }

        private void DrawTelemetry(PopgunClient client)
        {
            PopgunNetStats s = client.NetStats;
            Rect panel = new Rect(Vw - 334f, 54f, 320f, 392f);

            GUI.Box(SRect(panel), GUIContent.none, _telemetryCardStyle);
            if (Event.current.type == EventType.Repaint && _glMat != null)
            {
                GL.PushMatrix();
                _glMat.SetPass(0);
                GL.LoadPixelMatrix(0f, Vw, Vh, 0f);
                DrawRectOutline(panel, 1.5f, new Color(0.18f, 0.85f, 1.0f, 0.72f));
                GL.PopMatrix();
            }

            float x = panel.x + 12f;
            float w = panel.width - 24f;
            float y = panel.y + 10f;

            GUI.Label(SRect(x, y, w, 20f), "ENGINE TELEMETRY  [F3 / ~]", _telemetryHeaderStyle);
            y += 22f;

            // RTT row + sparkline
            Color rttCol = s.RttMs < 40.0
                ? new Color(0.35f, 1.0f, 0.55f)
                : (s.RttMs < 100.0 ? new Color(1.0f, 0.82f, 0.25f) : new Color(1.0f, 0.35f, 0.35f));
            DrawColoredTelemetryLine(new Rect(x, y, w, 17f), $"RTT: {s.RttMs:0.0} ms   |   Tick: {s.SnapshotTick}", rttCol);
            y += 18f;

            Rect rttSpark = new Rect(x, y, w, 34f);
            float rttMax = MaxSample(_rttSamples, 50f);
            DrawSparklineOverlay(rttSpark, _rttSamples, null, rttMax, new Color(0.18f, 0.95f, 1.0f, 0.95f), Color.clear, $"{rttMax:0} ms");
            y += 38f;

            // Payload KB/s row + dual RX/TX sparkline (RxKbps / TxKbps are already KB/s from session.telemetry)
            DrawColoredTelemetryLine(
                new Rect(x, y, w, 17f),
                $"Payload: {s.RxKbps:0.00} KB/s in  |  {s.TxKbps:0.00} KB/s out",
                new Color(0.82f, 0.93f, 1.0f));
            y += 18f;

            Rect bwSpark = new Rect(x, y, w, 34f);
            float bwMax = Mathf.Max(MaxSample(_bwInSamples, 4f), MaxSample(_bwOutSamples, 4f));
            DrawSparklineOverlay(
                bwSpark,
                _bwInSamples,
                _bwOutSamples,
                bwMax,
                new Color(0.22f, 1.0f, 0.62f, 0.95f),
                new Color(1.0f, 0.72f, 0.20f, 0.95f),
                $"{bwMax:0.0} KB/s");
            y += 40f;

            // Snapshot rate (health colored vs ServerTickHz)
            uint tickHz = s.ServerTickHz > 0 ? s.ServerTickHz : 20u;
            Color hzCol = s.SnapshotHz >= tickHz * 0.85
                ? new Color(0.35f, 1.0f, 0.55f)
                : (s.SnapshotHz >= tickHz * 0.45 ? new Color(1.0f, 0.82f, 0.25f) : new Color(1.0f, 0.35f, 0.35f));
            DrawColoredTelemetryLine(
                new Rect(x, y, w, 17f),
                $"Snapshot Rate: {s.SnapshotHz:0.1} / {tickHz} Hz",
                hzCol);
            y += 18f;

            // Loss / Snaps / In Hz
            Color lossCol = s.PacketLoss < 0.01
                ? new Color(0.82f, 0.93f, 1.0f)
                : (s.PacketLoss < 0.05 ? new Color(1.0f, 0.82f, 0.25f) : new Color(1.0f, 0.35f, 0.35f));
            DrawColoredTelemetryLine(
                new Rect(x, y, w, 17f),
                $"Loss: {s.PacketLoss * 100.0:0.1}%  |  In: {s.InputHz:0.0} Hz  |  Map ep {client.MapEpoch}",
                lossCol);
            y += 18f;

            // Entities / Bots / FPS
            int entityCount = (_game.ActiveEnemies?.Count ?? 0) + (client.IsConnected && !_game.IsPlayerDead ? 1 : 0);
            DrawColoredTelemetryLine(
                new Rect(x, y, w, 17f),
                $"Entities: {entityCount}  |  Bots: {client.BotCount}  |  FPS: {_smoothedFps:0}",
                new Color(0.82f, 0.93f, 1.0f));
            y += 18f;

            // Render Lerp Delta
            float lerpDelta = _game.RenderLerpDeltaMeters;
            Color deltaCol = lerpDelta < 1.5f
                ? new Color(0.35f, 1.0f, 0.55f)
                : (lerpDelta < 4.0f ? new Color(1.0f, 0.82f, 0.25f) : new Color(1.0f, 0.35f, 0.35f));
            DrawColoredTelemetryLine(
                new Rect(x, y, w, 17f),
                $"Render Lerp Delta: {lerpDelta:0.00} m",
                deltaCol);
            y += 22f;

            // Interactive visualizers + Reconnect button
            GUILayout.BeginArea(SRect(x, y, w, 30f));
            GUILayout.BeginHorizontal();
            _game.ShowServerGhost = GUILayout.Toggle(_game.ShowServerGhost, " Ghost", _toggleStyle, GUILayout.Width(SVal(82f)), GUILayout.Height(SVal(24f)));
            _game.ShowAoiRing = GUILayout.Toggle(_game.ShowAoiRing, " AOI Ring", _toggleStyle, GUILayout.Width(SVal(104f)), GUILayout.Height(SVal(24f)));
            if (GUILayout.Button("Reconnect", _btnStyle, GUILayout.ExpandWidth(true), GUILayout.Height(SVal(24f))))
            {
                string callsign = string.IsNullOrWhiteSpace(_playerName) ? "Maverick" : _playerName.Trim();
                _game.Reconnect(_serverAddr, callsign, EffectiveBotCount, (byte)_botDifficulty);
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            y += 30f;

            // Event Log (last 5 lifecycle events)
            GUI.Label(SRect(x, y, w, 16f), "EVENT LOG", _mfdHeaderStyle);
            y += 16f;
            IReadOnlyList<string> events = _game.TelemetryEvents;
            int count = events != null ? events.Count : 0;
            int start = Mathf.Max(0, count - 5);
            if (count == 0)
            {
                DrawColoredTelemetryLine(new Rect(x, y, w, 15f), "  (no events yet)", new Color(0.55f, 0.68f, 0.82f));
            }
            else
            {
                for (int i = count - 1; i >= start; i--)
                {
                    DrawColoredTelemetryLine(new Rect(x, y, w, 15f), events[i], new Color(0.68f, 0.84f, 0.96f));
                    y += 14.5f;
                }
            }
        }

        private void DrawColoredTelemetryLine(Rect r, string text, Color col)
        {
            Color prev = _telemetryLineStyle.normal.textColor;
            _telemetryLineStyle.normal.textColor = col;
            GUI.Label(SRect(r), text, _telemetryLineStyle);
            _telemetryLineStyle.normal.textColor = prev;
        }

        private static float MaxSample(List<float> samples, float floor)
        {
            float m = floor;
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i] > m)
                {
                    m = samples[i];
                }
            }
            return m;
        }

        private void DrawSparklineOverlay(
            Rect r,
            List<float> primary,
            List<float> secondary,
            float maxVal,
            Color primaryCol,
            Color secondaryCol,
            string maxLabel)
        {
            if (Event.current.type == EventType.Repaint && _glMat != null)
            {
                GL.PushMatrix();
                _glMat.SetPass(0);
                GL.LoadPixelMatrix(0f, Vw, Vh, 0f);
                DrawRect(r, new Color(0.02f, 0.04f, 0.08f, 0.90f));
                DrawLine(new Vector2(r.xMin, r.center.y), new Vector2(r.xMax, r.center.y), 1.0f, new Color(0.20f, 0.35f, 0.50f, 0.35f));
                DrawRectOutline(r, 1.0f, new Color(0.18f, 0.45f, 0.62f, 0.55f));
                DrawSparklineSamples(r, primary, maxVal, primaryCol);
                if (secondary != null)
                {
                    DrawSparklineSamples(r, secondary, maxVal, secondaryCol);
                }
                GL.PopMatrix();
            }

            GUI.Label(SRect(r.xMax - 84f, r.y + 1f, 80f, 14f), maxLabel, _telemetryTinyRightStyle);
        }

        private static void DrawSparklineSamples(Rect r, List<float> samples, float maxVal, Color col)
        {
            if (samples == null || samples.Count < 2 || maxVal <= 0.0001f)
            {
                return;
            }

            int n = samples.Count;
            float stepX = (r.width - 4f) / Mathf.Max(TelemetryHistoryLen - 1, 1);
            float startX = r.xMax - 2f - (n - 1) * stepX;
            Vector2 prev = Vector2.zero;
            for (int i = 0; i < n; i++)
            {
                float norm = Mathf.Clamp01(samples[i] / maxVal);
                Vector2 pt = new Vector2(startX + i * stepX, r.yMax - 2f - norm * (r.height - 4f));
                if (i > 0)
                {
                    DrawLine(prev, pt, 1.6f, col);
                }
                prev = pt;
            }
        }

        // =====================================================================
        // Immediate-mode GL Primitives (Apple Metal / D3D / Vulkan thickness-safe)
        // =====================================================================

        private static void DrawLine(Vector2 a, Vector2 b, float width, Color color)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.001f)
            {
                return;
            }

            Vector2 n = new Vector2(-d.y / len, d.x / len) * (width * 0.5f);
            GL.Begin(GL.QUADS);
            GL.Color(color);
            GL.Vertex3(a.x - n.x, a.y - n.y, 0f);
            GL.Vertex3(a.x + n.x, a.y + n.y, 0f);
            GL.Vertex3(b.x + n.x, b.y + n.y, 0f);
            GL.Vertex3(b.x - n.x, b.y - n.y, 0f);
            GL.End();
        }

        private static void DrawDashedLine(Vector2 a, Vector2 b, float dashLen, float gapLen, float width, Color color)
        {
            Vector2 diff = b - a;
            float total = diff.magnitude;
            if (total < 0.5f)
            {
                return;
            }

            Vector2 dir = diff / total;
            float pos = 0f;
            while (pos < total)
            {
                float end = Mathf.Min(pos + dashLen, total);
                DrawLine(a + dir * pos, a + dir * end, width, color);
                pos += dashLen + gapLen;
            }
        }

        private static void DrawRect(Rect r, Color color)
        {
            GL.Begin(GL.QUADS);
            GL.Color(color);
            GL.Vertex3(r.xMin, r.yMin, 0f);
            GL.Vertex3(r.xMax, r.yMin, 0f);
            GL.Vertex3(r.xMax, r.yMax, 0f);
            GL.Vertex3(r.xMin, r.yMax, 0f);
            GL.End();
        }

        private static void DrawRectOutline(Rect r, float width, Color color)
        {
            Vector2 tl = new Vector2(r.xMin, r.yMin);
            Vector2 tr = new Vector2(r.xMax, r.yMin);
            Vector2 br = new Vector2(r.xMax, r.yMax);
            Vector2 bl = new Vector2(r.xMin, r.yMax);
            DrawLine(tl, tr, width, color);
            DrawLine(tr, br, width, color);
            DrawLine(br, bl, width, color);
            DrawLine(bl, tl, width, color);
        }

        private static void DrawDiamond(Vector2 c, float radius, float width, Color color)
        {
            Vector2 top = c + new Vector2(0f, -radius);
            Vector2 right = c + new Vector2(radius, 0f);
            Vector2 bottom = c + new Vector2(0f, radius);
            Vector2 left = c + new Vector2(-radius, 0f);
            DrawLine(top, right, width, color);
            DrawLine(right, bottom, width, color);
            DrawLine(bottom, left, width, color);
            DrawLine(left, top, width, color);
        }

        private static void DrawCornerBrackets(Vector2 c, float r, float arm, float width, Color color)
        {
            DrawLine(c + new Vector2(-r, -r), c + new Vector2(-r + arm, -r), width, color);
            DrawLine(c + new Vector2(-r, -r), c + new Vector2(-r, -r + arm), width, color);
            DrawLine(c + new Vector2(r, -r), c + new Vector2(r - arm, -r), width, color);
            DrawLine(c + new Vector2(r, -r), c + new Vector2(r, -r + arm), width, color);
            DrawLine(c + new Vector2(-r, r), c + new Vector2(-r + arm, r), width, color);
            DrawLine(c + new Vector2(-r, r), c + new Vector2(-r, r - arm), width, color);
            DrawLine(c + new Vector2(r, r), c + new Vector2(r - arm, r), width, color);
            DrawLine(c + new Vector2(r, r), c + new Vector2(r, r - arm), width, color);
        }

        private static void DrawArc(Vector2 c, float radius, float a0, float a1, int steps, float width, Color color)
        {
            Vector2 prev = c + new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)) * radius;
            for (int i = 1; i <= steps; i++)
            {
                float a = Mathf.Lerp(a0, a1, (float)i / steps);
                Vector2 next = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius;
                DrawLine(prev, next, width, color);
                prev = next;
            }
        }

        private static void DrawEllipse(Vector2 c, float rx, float ry, int steps, float width, Color color)
        {
            Vector2 prev = c + new Vector2(rx, 0f);
            for (int i = 1; i <= steps; i++)
            {
                float a = (Mathf.PI * 2f * i) / steps;
                Vector2 next = c + new Vector2(Mathf.Cos(a) * rx, Mathf.Sin(a) * ry);
                DrawLine(prev, next, width, color);
                prev = next;
            }
        }

        private static void DrawPoly(Vector2[] pts, Color color)
        {
            if (pts == null || pts.Length < 3)
            {
                return;
            }

            GL.Begin(GL.TRIANGLES);
            GL.Color(color);
            for (int i = 1; i < pts.Length - 1; i++)
            {
                GL.Vertex3(pts[0].x, pts[0].y, 0f);
                GL.Vertex3(pts[i].x, pts[i].y, 0f);
                GL.Vertex3(pts[i + 1].x, pts[i + 1].y, 0f);
            }
            GL.End();
        }

        private static float NormalizeDegrees(float deg)
        {
            float m = deg % 360f;
            return m < 0f ? m + 360f : m;
        }
    }
}
