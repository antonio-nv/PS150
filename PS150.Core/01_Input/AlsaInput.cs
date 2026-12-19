using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PS150.Core.Common;

namespace PS150.Core.Input
{
    /// <summary>
    /// krok122: vstup zvuku (mikrofon) přes ALSA (Linux) - přímo, bez PulseAudio/
    /// PipeWire. Zrcadlový protějšek k PS150.Core.Output.AlsaOutput (viz tam pro
    /// vysvětlení P/Invoke přístupu a proč to Windows nijak neobtěžuje) - jen
    /// místo snd_pcm_writei čte snd_pcm_readi a otevírá zařízení jako
    /// SND_PCM_STREAM_CAPTURE místo SND_PCM_STREAM_PLAYBACK.
    ///
    /// Mikrofon na ASRocku je typicky mono (1 kanál) - viz Channels v konstruktoru.
    /// Výchozí název zařízení "default" (na rozdíl od AlsaOutput, kde je výchozí
    /// "surround51:0") - mikrofonní vstup obvykle nemá zvláštní alias v
    /// asound.conf, takže je bezpečnější začít s obecným "default" a případně
    /// přepsat přes --mic-device, až se ukáže, pod jakým jménem ALSA mikrofon vidí.
    ///
    /// Čtení je blokující (viz IAudioInput.Read): volání trvá tak dlouho, než karta
    /// nasbírá dost vzorků, což určuje tempo zpracování.
    /// </summary>
    public sealed class AlsaInput : IAudioInput
    {
        // ---- ALSA konstanty (z alsa/pcm.h) ----
        private const string Lib = "libasound.so.2";
        private const int SND_PCM_STREAM_CAPTURE = 1;
        private const int SND_PCM_ACCESS_RW_INTERLEAVED = 3;
        private const int SND_PCM_FORMAT_S16_LE = 2;
        private const int SND_PCM_FORMAT_S32_LE = 10;
        private const int SND_PCM_FORMAT_FLOAT_LE = 14;
        private const int EPIPE = 32;   // overrun (buffer přetekl, než se stihlo číst) - po recover se pokračuje

        [DllImport(Lib)]
        private static extern int snd_pcm_open(out IntPtr pcm, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int stream, int mode);

        [DllImport(Lib)]
        private static extern int snd_pcm_set_params(IntPtr pcm, int format, int access, uint channels, uint rate, int softResample, uint latencyUs);

        [DllImport(Lib, EntryPoint = "snd_pcm_readi")]
        private static extern nint snd_pcm_readi_float(IntPtr pcm, ref float buffer, nuint frames);

        [DllImport(Lib, EntryPoint = "snd_pcm_readi")]
        private static extern nint snd_pcm_readi_short(IntPtr pcm, ref short buffer, nuint frames);

        [DllImport(Lib, EntryPoint = "snd_pcm_readi")]
        private static extern nint snd_pcm_readi_int(IntPtr pcm, ref int buffer, nuint frames);

        [DllImport(Lib)]
        private static extern int snd_pcm_recover(IntPtr pcm, int err, int silent);

        [DllImport(Lib)]
        private static extern int snd_pcm_close(IntPtr pcm);

        [DllImport(Lib)]
        private static extern IntPtr snd_strerror(int errnum);

        // ---- stav ----
        private IntPtr _pcm = IntPtr.Zero;
        private readonly int _format;
        private short[] _shortBuffer = Array.Empty<short>();
        private int[] _intBuffer = Array.Empty<int>();

        public string DeviceName { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public int LatencyMs { get; }

        /// <summary>True = karta posílá 32bitový float přímo (bez převodu).</summary>
        public bool UsesFloat => _format == SND_PCM_FORMAT_FLOAT_LE;

        /// <summary>Formát, ve kterém se čte z karty: "float 32", "int 32" nebo "int 16".</summary>
        public string FormatName => _format switch
        {
            SND_PCM_FORMAT_FLOAT_LE => "float 32",
            SND_PCM_FORMAT_S32_LE => "int 32",
            _ => "int 16"
        };

        /// <summary>Kolikrát od otevření přetekl vstupní buffer (ztráta vzorků). U zdravého systému zůstává 0.</summary>
        public int UnderrunCount { get; private set; }

        public AlsaInput(string deviceName = "default", int channels = 1, int sampleRate = 48000, int latencyMs = 50)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("AlsaInput funguje jen na Linuxu.");

            if (channels < 1 || channels > 32) throw new ArgumentOutOfRangeException(nameof(channels));
            if (sampleRate < 8000 || sampleRate > 384000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (latencyMs < 5 || latencyMs > 2000) throw new ArgumentOutOfRangeException(nameof(latencyMs));

            DeviceName = deviceName;
            Channels = channels;
            SampleRate = sampleRate;
            LatencyMs = latencyMs;

            // Formáty zkoušíme od nejlepšího: float (bez ztráty), pak 32 bitů, pak 16 bitů -
            // stejné pořadí jako AlsaOutput. Po neúspěšném nastavení zařízení znovu
            // zavřeme a otevřeme, ať v něm nezůstane napůl nastavený stav.
            int[] formats = { SND_PCM_FORMAT_FLOAT_LE, SND_PCM_FORMAT_S32_LE, SND_PCM_FORMAT_S16_LE };
            var errors = new System.Collections.Generic.List<string>();

            foreach (int format in formats)
            {
                if (TryOpen(format, out string error))
                {
                    _format = format;
                    return;
                }
                errors.Add(error);
            }

            throw new InvalidOperationException(
                $"ALSA: mikrofon '{deviceName}' se nepodařilo otevřít ({channels} kanálů, {sampleRate} Hz). " +
                string.Join("; ", errors));
        }

        private bool TryOpen(int format, out string error)
        {
            int rc = snd_pcm_open(out IntPtr pcm, DeviceName, SND_PCM_STREAM_CAPTURE, 0);
            if (rc < 0)
            {
                error = $"snd_pcm_open: {Describe(rc)}";
                return false;
            }

            rc = snd_pcm_set_params(
                pcm, format, SND_PCM_ACCESS_RW_INTERLEAVED,
                (uint)Channels, (uint)SampleRate,
                1,                              // soft_resample: ALSA smí přepočítat kmitočet, když ho karta nemá
                (uint)(LatencyMs * 1000));      // požadovaná celková latence v mikrosekundách

            if (rc < 0)
            {
                snd_pcm_close(pcm);
                error = $"snd_pcm_set_params: {Describe(rc)}";
                return false;
            }

            _pcm = pcm;
            error = string.Empty;
            return true;
        }

        public void Read(Span<float> interleaved)
        {
            if (_pcm == IntPtr.Zero) throw new ObjectDisposedException(nameof(AlsaInput));

            int frames = interleaved.Length / Channels;
            if (frames == 0) return;

            if (_format == SND_PCM_FORMAT_FLOAT_LE)
            {
                ReadFloat(interleaved, frames);
            }
            else if (_format == SND_PCM_FORMAT_S32_LE)
            {
                if (_intBuffer.Length < frames * Channels)
                    _intBuffer = new int[frames * Channels];

                ReadInt(frames);

                for (int i = 0; i < frames * Channels; i++)
                {
                    interleaved[i] = _intBuffer[i] / 2147483520f;
                }
            }
            else
            {
                if (_shortBuffer.Length < frames * Channels)
                    _shortBuffer = new short[frames * Channels];

                ReadShort(frames);

                for (int i = 0; i < frames * Channels; i++)
                {
                    interleaved[i] = _shortBuffer[i] / 32767f;
                }
            }
        }

        private void ReadFloat(Span<float> samples, int frames)
        {
            int done = 0;
            int failures = 0;

            while (done < frames)
            {
                Span<float> slice = samples.Slice(done * Channels);
                nint read = snd_pcm_readi_float(
                    _pcm, ref MemoryMarshal.GetReference(slice), (nuint)(frames - done));

                if (read < 0)
                {
                    Recover((int)read, ref failures);
                    continue;
                }

                failures = 0;
                done += (int)read;
            }
        }

        private void ReadInt(int frames)
        {
            int done = 0;
            int failures = 0;

            while (done < frames)
            {
                Span<int> slice = _intBuffer.AsSpan(done * Channels, (frames - done) * Channels);
                nint read = snd_pcm_readi_int(
                    _pcm, ref MemoryMarshal.GetReference(slice), (nuint)(frames - done));

                if (read < 0)
                {
                    Recover((int)read, ref failures);
                    continue;
                }

                failures = 0;
                done += (int)read;
            }
        }

        private void ReadShort(int frames)
        {
            int done = 0;
            int failures = 0;

            while (done < frames)
            {
                Span<short> slice = _shortBuffer.AsSpan(done * Channels, (frames - done) * Channels);
                nint read = snd_pcm_readi_short(
                    _pcm, ref MemoryMarshal.GetReference(slice), (nuint)(frames - done));

                if (read < 0)
                {
                    Recover((int)read, ref failures);
                    continue;
                }

                failures = 0;
                done += (int)read;
            }
        }

        /// <summary>
        /// Zotavení po chybě čtení. Nejčastější je overrun (-EPIPE): buffer přetekl,
        /// protože se vzorky nestihly vyzvednout. ALSA se z něj umí sama zotavit;
        /// pokud se ale chyba opakuje pořád dokola, raději vyhodíme výjimku, ať se
        /// nezacyklíme.
        /// </summary>
        private void Recover(int error, ref int failures)
        {
            failures++;
            if (error == -EPIPE) UnderrunCount++;

            int rc = snd_pcm_recover(_pcm, error, 1);
            if (rc < 0 || failures > 5)
            {
                throw new InvalidOperationException(
                    $"ALSA: čtení z '{DeviceName}' selhalo: {Describe(error)} (zotavení: {Describe(rc)}).");
            }
        }

        private static string Describe(int errorCode)
        {
            try
            {
                IntPtr p = snd_strerror(errorCode);
                string? text = p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
                return $"{text ?? "?"} ({errorCode})";
            }
            catch
            {
                return $"chyba {errorCode}";
            }
        }

        public void Dispose()
        {
            if (_pcm == IntPtr.Zero) return;

            IntPtr pcm = _pcm;
            _pcm = IntPtr.Zero;

            try { snd_pcm_close(pcm); } catch { }
        }
    }
}
