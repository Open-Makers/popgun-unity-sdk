using System;
using UnityEditor;
using UnityEngine;

namespace Popgun.SpaceArena.Editor
{
    /// <summary>
    /// Configures audio import settings so full-length CC0 music MP3s stream from disk
    /// instead of decompressing ~200 MB of PCM into RAM on startup.
    /// </summary>
    public sealed class SpaceArenaAssetPostprocessor : AssetPostprocessor
    {
        private void OnPreprocessAudio()
        {
            if (!assetPath.StartsWith("Assets/Resources/Audio/", StringComparison.Ordinal))
            {
                return;
            }

            AudioImporter importer = (AudioImporter)assetImporter;
            if (assetPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                AudioImporterSampleSettings settings = importer.defaultSampleSettings;
                settings.loadType = AudioClipLoadType.Streaming;
                settings.compressionFormat = AudioCompressionFormat.Vorbis;
                settings.quality = 0.7f;
                importer.defaultSampleSettings = settings;
                importer.loadInBackground = true;
            }
        }
    }
}
