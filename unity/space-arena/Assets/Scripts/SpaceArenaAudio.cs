using UnityEngine;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Space Arena music &amp; SFX manager backed by CC0 Synthaurion music tracks (MP3)
    /// and Kenney Sci-Fi Sounds (OGG), plus a dynamic 3-layer ship engine mixer.
    /// </summary>
    public sealed class SpaceArenaAudio : MonoBehaviour
    {
        private const string MenuMusicPath = "Audio/01-1087500-Synthaurion-Rebelion";
        private static readonly string[] GameMusicPaths =
        {
            "Audio/02-649992-Synthaurion-InTheWellOfFate",
            "Audio/03-649982-Synthaurion-TheRiseOfTheNewSun",
            "Audio/04-649989-Synthaurion-NewLife",
            "Audio/05-649987-Synthaurion-TowardsTheStarOfHope",
        };

        private AudioClip _menuTrack;
        private AudioClip[] _gameTracks;

        private AudioClip[] _sfxLaserPlayer;
        private AudioClip[] _sfxLaserBot;
        private AudioClip[] _sfxHit;
        private AudioClip _sfxShieldHit;
        private AudioClip[] _sfxExplosion;
        private AudioClip _sfxLockBeep;
        private AudioClip _sfxLockAcquired;
        private AudioClip _sfxLockDenied;
        private AudioClip _sfxMissileLaunch;

        private AudioSource _musicSource;
        private AudioSource[] _sfxPool;
        private int _sfxIndex;

        private AudioSource _humSource;
        private AudioSource _turbineSource;
        private AudioSource _boostSource;

        private bool _musicEnabled = true;
        private bool _sfxEnabled = true;
        private float _musicVolume = 0.55f;
        private bool _inGameplayMusic;
        private int _gameTrackIndex;
        private bool _engineActive;
        private float _smoothSpeed;
        private float _smoothThrust;
        private float _smoothBoost;

        public bool MusicEnabled
        {
            get => _musicEnabled;
            set
            {
                _musicEnabled = value;
                ApplyMusicSettings();
            }
        }

        public bool SfxEnabled
        {
            get => _sfxEnabled;
            set
            {
                _sfxEnabled = value;
                if (!_sfxEnabled)
                {
                    StopEngineLoops();
                }
            }
        }

        public float MusicVolume
        {
            get => _musicVolume;
            set
            {
                _musicVolume = Mathf.Clamp01(value);
                ApplyMusicSettings();
            }
        }

        public float MasterVolume
        {
            get => _musicVolume;
            set => MusicVolume = value;
        }

        public int LoadedSfxCount { get; private set; }
        public int LoadedMusicCount { get; private set; }
        public int ProceduralSfxCount { get; private set; }

        private void Awake()
        {
            LoadAudioClips();
            BuildAudioSources();
            BuildProceduralMissileSfx();
            ApplyMusicSettings();
        }

        private void OnDestroy()
        {
            DestroyClip(ref _sfxLockBeep);
            DestroyClip(ref _sfxLockAcquired);
            DestroyClip(ref _sfxLockDenied);
            DestroyClip(ref _sfxMissileLaunch);
            ProceduralSfxCount = 0;
        }

        private static void DestroyClip(ref AudioClip clip)
        {
            if (clip == null) return;
            if (Application.isPlaying) Destroy(clip);
            else DestroyImmediate(clip);
            clip = null;
        }

        public void LoadAudioClips()
        {
            _menuTrack = Resources.Load<AudioClip>(MenuMusicPath);
            _gameTracks = LoadClips(GameMusicPaths);
            LoadedMusicCount = (_menuTrack != null ? 1 : 0) + _gameTracks.Length;

            _sfxLaserPlayer = LoadClips(new[]
            {
                "Audio/Sfx/laserLarge_000",
                "Audio/Sfx/laserLarge_001",
                "Audio/Sfx/laserLarge_002",
            });
            _sfxLaserBot = LoadClips(new[]
            {
                "Audio/Sfx/laserSmall_000",
                "Audio/Sfx/laserSmall_001",
                "Audio/Sfx/laserSmall_002",
            });
            _sfxHit = LoadClips(new[]
            {
                "Audio/Sfx/impactMetal_000",
                "Audio/Sfx/impactMetal_002",
            });
            _sfxShieldHit = Resources.Load<AudioClip>("Audio/Sfx/forceField_000");
            _sfxExplosion = LoadClips(new[]
            {
                "Audio/Sfx/explosionCrunch_000",
                "Audio/Sfx/explosionCrunch_002",
                "Audio/Sfx/lowFrequency_explosion_000",
            });

            LoadedSfxCount = _sfxLaserPlayer.Length + _sfxLaserBot.Length + _sfxHit.Length
                + (_sfxShieldHit != null ? 1 : 0) + _sfxExplosion.Length;
        }

        private void BuildAudioSources()
        {
            _musicSource = CreateSource("MusicPlayer", loop: true);

            _sfxPool = new AudioSource[12];
            for (int i = 0; i < _sfxPool.Length; i++)
            {
                _sfxPool[i] = CreateSource($"SfxPlayer_{i}", loop: false);
            }

            _humSource = CreateLoopSource("EngineHum", "Audio/Sfx/spaceEngineLow_000");
            _turbineSource = CreateLoopSource("EngineTurbine", "Audio/Sfx/spaceEngineSmall_000");
            _boostSource = CreateLoopSource("EngineBoost", "Audio/Sfx/thrusterFire_000");
            if (_humSource.clip != null) LoadedSfxCount++;
            if (_turbineSource.clip != null) LoadedSfxCount++;
            if (_boostSource.clip != null) LoadedSfxCount++;
        }

        private AudioSource CreateSource(string childName, bool loop)
        {
            GameObject go = new GameObject(childName);
            go.transform.SetParent(transform, false);
            AudioSource src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = loop;
            src.spatialBlend = 0f;
            return src;
        }

        private AudioSource CreateLoopSource(string childName, string clipPath)
        {
            AudioSource src = CreateSource(childName, loop: true);
            src.clip = Resources.Load<AudioClip>(clipPath);
            src.volume = 0f;
            return src;
        }

        private static AudioClip[] LoadClips(string[] paths)
        {
            int valid = 0;
            AudioClip[] temp = new AudioClip[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                AudioClip c = Resources.Load<AudioClip>(paths[i]);
                if (c != null)
                {
                    temp[valid++] = c;
                }
            }

            if (valid == paths.Length)
            {
                return temp;
            }

            AudioClip[] trimmed = new AudioClip[valid];
            for (int i = 0; i < valid; i++)
            {
                trimmed[i] = temp[i];
            }
            return trimmed;
        }

        public void SetGameplayMode(bool connectedInArena)
        {
            if (_inGameplayMusic != connectedInArena)
            {
                _inGameplayMusic = connectedInArena;
                if (_inGameplayMusic && _gameTracks != null && _gameTracks.Length > 0)
                {
                    _gameTrackIndex = Random.Range(0, _gameTracks.Length);
                }
                StartDesiredMusicTrack();
            }
            else if (_musicEnabled && _musicSource != null && !_musicSource.isPlaying)
            {
                // Advance cycling gameplay playlist once a track finishes playing.
                if (_inGameplayMusic
                    && _musicSource.clip != null
                    && _musicSource.clip.loadState == AudioDataLoadState.Loaded
                    && _gameTracks != null
                    && _gameTracks.Length > 0)
                {
                    _gameTrackIndex = (_gameTrackIndex + 1) % _gameTracks.Length;
                    StartDesiredMusicTrack();
                }
                else if (!_inGameplayMusic && _menuTrack != null)
                {
                    StartDesiredMusicTrack();
                }
            }
        }

        private void ApplyMusicSettings()
        {
            if (_musicSource == null)
            {
                return;
            }

            float targetVol = _inGameplayMusic ? _musicVolume * 0.72f : _musicVolume * 0.85f;
            _musicSource.volume = _musicEnabled ? Mathf.Clamp01(targetVol) : 0f;

            if (!_musicEnabled)
            {
                if (_musicSource.isPlaying)
                {
                    _musicSource.Pause();
                }
                return;
            }

            if (_musicSource.clip == null)
            {
                StartDesiredMusicTrack();
            }
            else if (!_musicSource.isPlaying)
            {
                _musicSource.UnPause();
                if (!_musicSource.isPlaying)
                {
                    _musicSource.Play();
                }
            }
        }

        private void StartDesiredMusicTrack()
        {
            if (_musicSource == null)
            {
                return;
            }

            if (_inGameplayMusic && _gameTracks != null && _gameTracks.Length > 0)
            {
                _musicSource.loop = false;
                _musicSource.clip = _gameTracks[_gameTrackIndex % _gameTracks.Length];
            }
            else
            {
                _musicSource.loop = true;
                _musicSource.clip = _menuTrack;
            }

            float targetVol = _inGameplayMusic ? _musicVolume * 0.72f : _musicVolume * 0.85f;
            _musicSource.volume = _musicEnabled ? Mathf.Clamp01(targetVol) : 0f;

            if (_musicEnabled && _musicSource.clip != null)
            {
                _musicSource.Play();
            }
        }

        public void PlayLaserPlayer()
        {
            PlayVariant(_sfxLaserPlayer, 0.55f, 1f, 0.07f);
        }

        public void PlayLaserBot(float distanceRatio = 0f)
        {
            float atten = Mathf.Lerp(0.42f, 0.12f, Mathf.Clamp01(distanceRatio));
            PlayVariant(_sfxLaserBot, atten, 1f, 0.09f);
        }

        public void PlayShieldHit(float volumeScale = 0.85f, float pitchJitter = 0.08f)
        {
            if (_sfxShieldHit != null)
            {
                PlayClip(_sfxShieldHit, volumeScale * 0.80f, 1.04f, pitchJitter);
            }
            else
            {
                PlayVariant(_sfxHit, volumeScale * 0.80f, 1.12f, pitchJitter);
            }
        }

        public void PlayHit(float volumeScale = 0.85f, float pitchJitter = 0.08f)
        {
            PlayVariant(_sfxHit, volumeScale * 0.85f, 1f, pitchJitter);
        }

        public void PlayExplosion(float volumeScale = 1.0f, float pitchJitter = 0.06f)
        {
            PlayVariant(_sfxExplosion, volumeScale, 1f, pitchJitter);
        }

        public void PlayLockBeep(float progress)
        {
            EnsureProceduralMissileSfx();
            PlayClip(_sfxLockBeep, 0.55f, Mathf.Lerp(0.92f, 1.38f, Mathf.Clamp01(progress)), 0f);
        }

        public void PlayLockAcquired()
        {
            EnsureProceduralMissileSfx();
            PlayClip(_sfxLockAcquired, 0.72f, 1.0f, 0f);
        }

        public void PlayLockDenied()
        {
            EnsureProceduralMissileSfx();
            PlayClip(_sfxLockDenied, 0.52f, 1.0f, 0f);
        }

        public void PlayMissileLaunch()
        {
            EnsureProceduralMissileSfx();
            PlayClip(_sfxMissileLaunch, 0.88f, 1.0f, 0.05f);
        }

        public void BuildProceduralMissileSfx()
        {
            DestroyClip(ref _sfxLockBeep);
            DestroyClip(ref _sfxLockAcquired);
            DestroyClip(ref _sfxLockDenied);
            DestroyClip(ref _sfxMissileLaunch);

            _sfxLockBeep = SynthTone("LockBeep", 880f, 940f, 0.055f, 0.38f);
            _sfxLockAcquired = SynthDualTone("LockAcquired", 1240f, 1660f, 0.19f, 0.45f);
            _sfxLockDenied = SynthTone("LockDenied", 240f, 185f, 0.11f, 0.32f);
            _sfxMissileLaunch = SynthMissileWhoosh("MissileLaunch", 0.28f);
            ProceduralSfxCount = 4;
        }

        private void EnsureProceduralMissileSfx()
        {
            if (_sfxLockBeep == null)
            {
                BuildProceduralMissileSfx();
            }
        }

        private static AudioClip SynthTone(string clipName, float f0, float f1, float dur, float amp)
        {
            const int rate = 22050;
            int count = Mathf.Max(1, Mathf.RoundToInt(dur * rate));
            float[] samples = new float[count];
            float phase = 0f;
            for (int i = 0; i < count; i++)
            {
                float t = (float)i / count;
                float freq = Mathf.Lerp(f0, f1, t);
                phase += Mathf.PI * 2f * freq / rate;
                float env = Mathf.Min(1f, t * 14f) * Mathf.Min(1f, (1f - t) * 8f);
                samples[i] = Mathf.Clamp(Mathf.Sin(phase) * amp * env, -1f, 1f);
            }
            AudioClip clip = AudioClip.Create(clipName, count, 1, rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip SynthDualTone(string clipName, float fA, float fB, float dur, float amp)
        {
            const int rate = 22050;
            int count = Mathf.Max(1, Mathf.RoundToInt(dur * rate));
            float[] samples = new float[count];
            float phase = 0f;
            for (int i = 0; i < count; i++)
            {
                float t = (float)i / count;
                float freq = t < 0.45f ? fA : fB;
                phase += Mathf.PI * 2f * freq / rate;
                float env = Mathf.Min(1f, t * 20f) * Mathf.Min(1f, (1f - t) * 6f);
                float wave = Mathf.Sin(phase) * 0.8f + Mathf.Sin(phase * 2f) * 0.2f;
                samples[i] = Mathf.Clamp(wave * amp * env, -1f, 1f);
            }
            AudioClip clip = AudioClip.Create(clipName, count, 1, rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip SynthMissileWhoosh(string clipName, float dur)
        {
            const int rate = 22050;
            int count = Mathf.Max(1, Mathf.RoundToInt(dur * rate));
            float[] samples = new float[count];
            uint rng = 424242u;
            float lp = 0f;
            float phase = 0f;
            for (int i = 0; i < count; i++)
            {
                float t = (float)i / count;
                rng = rng * 1664525u + 1013904223u;
                float noise = ((rng & 0xFFFFu) / 32767.5f) - 1f;
                lp = Mathf.Lerp(lp, noise, Mathf.Lerp(0.32f, 0.08f, t));
                phase += Mathf.PI * 2f * Mathf.Lerp(165f, 58f, t) / rate;
                float thump = Mathf.Sin(phase) * Mathf.Exp(-t * 9f) * 0.55f;
                float env = Mathf.Min(1f, t * 24f) * Mathf.Pow(1f - t, 1.25f);
                samples[i] = Mathf.Clamp((lp * 0.65f + thump) * env * 0.85f, -1f, 1f);
            }
            AudioClip clip = AudioClip.Create(clipName, count, 1, rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        public void PlayCollision(float impactSpeed)
        {
            float intensity = Mathf.Clamp(impactSpeed / 120f, 0.6f, 1.5f);
            float t = Mathf.Clamp01(intensity / 1.5f);
            float pitchBase = Mathf.Lerp(1.12f, 0.70f, t);
            PlayVariant(_sfxHit, intensity * 0.95f, pitchBase, 0.06f);
            if (_sfxExplosion != null && _sfxExplosion.Length >= 3)
            {
                PlayClip(_sfxExplosion[2], intensity * 0.85f, Mathf.Lerp(1.05f, 0.78f, t), 0.05f);
            }
        }

        public void UpdateEngine(float dt, bool active, float speedRatio, float thrustMag, bool boosting)
        {
            float master = Mathf.Max(0.22f, _musicVolume + 0.25f);
            bool shouldPlay = active && _sfxEnabled;
            if (!shouldPlay)
            {
                if (_engineActive)
                {
                    StopEngineLoops();
                }
                _smoothSpeed = 0f;
                _smoothThrust = 0f;
                _smoothBoost = 0f;
                return;
            }

            if (!_engineActive)
            {
                _engineActive = true;
                StartLoopIfReady(_humSource);
                StartLoopIfReady(_turbineSource);
                StartLoopIfReady(_boostSource);
            }

            float spd = Mathf.Clamp(speedRatio, 0f, 1.35f);
            float thr = Mathf.Clamp01(thrustMag);
            float bst = boosting ? 1f : 0f;
            float rate = Mathf.Min(1f, dt * 7.5f);
            _smoothSpeed = Mathf.Lerp(_smoothSpeed, spd, rate);
            _smoothThrust = Mathf.Lerp(_smoothThrust, thr, rate);
            _smoothBoost = Mathf.Lerp(_smoothBoost, bst, Mathf.Min(1f, dt * 9f));

            float drive = Mathf.Clamp(_smoothThrust * 0.65f + _smoothSpeed * 0.35f, 0f, 1.2f);

            if (_humSource != null)
            {
                _humSource.volume = Mathf.Clamp01(master * Mathf.Lerp(0.18f, 0.42f, Mathf.Clamp01(drive + _smoothBoost * 0.35f)));
                _humSource.pitch = Mathf.Lerp(0.82f, 1.35f, Mathf.Clamp01(drive * 0.85f)) + _smoothBoost * 0.20f;
            }

            if (_turbineSource != null)
            {
                _turbineSource.volume = Mathf.Clamp01(master * Mathf.Lerp(0.03f, 0.28f, Mathf.Clamp01(drive * 0.90f + _smoothBoost * 0.40f)));
                _turbineSource.pitch = Mathf.Lerp(0.75f, 1.65f, Mathf.Clamp01(drive * 0.85f)) + _smoothBoost * 0.32f;
            }

            if (_boostSource != null)
            {
                float roar = Mathf.Clamp01(_smoothBoost * 0.95f + Mathf.Max(0f, _smoothThrust - 0.55f) * 0.30f);
                _boostSource.volume = Mathf.Clamp01(master * roar * 0.45f);
                _boostSource.pitch = Mathf.Lerp(0.92f, 1.26f, _smoothBoost);
            }
        }

        private static void StartLoopIfReady(AudioSource src)
        {
            if (src != null && src.clip != null && !src.isPlaying)
            {
                src.Play();
            }
        }

        private void StopEngineLoops()
        {
            _engineActive = false;
            if (_humSource != null && _humSource.isPlaying) _humSource.Stop();
            if (_turbineSource != null && _turbineSource.isPlaying) _turbineSource.Stop();
            if (_boostSource != null && _boostSource.isPlaying) _boostSource.Stop();
        }

        private void PlayVariant(AudioClip[] pool, float volumeScale, float basePitch, float pitchJitter)
        {
            if (pool == null || pool.Length == 0)
            {
                return;
            }
            AudioClip clip = pool[Random.Range(0, pool.Length)];
            PlayClip(clip, volumeScale, basePitch, pitchJitter);
        }

        private void PlayClip(AudioClip clip, float volumeScale, float basePitch, float pitchJitter)
        {
            if (!_sfxEnabled || clip == null || _sfxPool == null || _sfxPool.Length == 0)
            {
                return;
            }

            AudioSource src = _sfxPool[_sfxIndex % _sfxPool.Length];
            _sfxIndex++;
            src.clip = clip;
            src.pitch = Mathf.Max(0.25f, basePitch + Random.Range(-pitchJitter, pitchJitter));
            src.volume = Mathf.Clamp01(volumeScale);
            src.Play();
        }
    }
}
