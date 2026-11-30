using System.Runtime.InteropServices;
using BrainstormBuddy.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Системное эхоподавление Windows Voice Capture DSP (ТЗ §4.5.4): перевод WASAPI
/// mic-стрима в категорию <c>AudioCategory_Communications</c> через COM
/// <c>IAudioClient2::SetClientProperties</c> — строго ДО <c>IAudioClient::Initialize</c>
/// (в NAudio <c>Initialize</c> вызывается внутри <see cref="WasapiCapture.StartRecording"/>,
/// поэтому свойства выставляем на <c>MMDevice.AudioClient</c> до старта захвата).
/// Полный <c>try/catch</c>: на железе без поддержки IAudioClient2/категории просто
/// логируем <c>Warn</c> и продолжаем захват в обычном режиме — микрофон никогда
/// не должен отваливаться из-за DSP-тумблера.
/// </summary>
internal static class VoiceCaptureDspHelper
{
    // AudioStreamCategory.Communications (AUDIO_STREAM_CATEGORY)
    private const int AudioCategoryCommunications = 2;

    /// <summary>
    /// Выставляет категорию Communications (режим речевого захвата + системный AEC)
    /// на аудиоклиенте устройства. Возвращает true, если удалось.
    /// ВНИМАНИЕ: вызывать до StartRecording/Initialize аудиоклиента.
    /// </summary>
    public static bool TryEnableCommunicationsCategory(MMDevice micDevice, LoggingService? logger)
    {
        try
        {
            // MMDevice.AudioClient активирует IAudioClient БЕЗ Initialize —
            // WasapiCapture ниже переиспользует этот же клиент.
            var audioClient = micDevice.AudioClient;
            var field = typeof(AudioClient).GetField(
                "audioClientInterface",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field?.GetValue(audioClient) is not IAudioClient2Native client2)
            {
                logger?.Warn(
                    "VoiceDSP: IAudioClient2 недоступен (не удалось получить COM-объект) — " +
                    "захват идёт без Communications/AEC", "Voice");
                return false;
            }

            var props = new VoiceAudioClientProperties
            {
                cbSize = Marshal.SizeOf<VoiceAudioClientProperties>(),
                bIsOffload = 0,
                eCategory = AudioCategoryCommunications,
                options = 0 // AUDCLNT_STREAMOPTIONS_NONE
            };
            var hr = client2.SetClientProperties(ref props);
            if (hr != 0)
            {
                logger?.Warn(
                    $"VoiceDSP: IAudioClient2.SetClientProperties(Communications) вернул 0x{hr:X8} — " +
                    "категория не принята драйвером, захват без AEC", "Voice");
                return false;
            }

            logger?.Info(
                $"VoiceDSP: категория Communications активна на '{SafeName(micDevice)}' — " +
                "системный Voice Capture DSP/AEC включён", "Voice");
            return true;
        }
        catch (Exception ex)
        {
            logger?.Warn(
                $"VoiceDSP: не удалось включить Communications/AEC ({ex.GetType().Name}: {ex.Message}) — " +
                "захват без DSP", "Voice");
            return false;
        }
    }

    /// <summary>
    /// Резолвит capture-эндпойнт по Id из настроек (GUID MMDevice). Возвращает
    /// живой <see cref="MMDevice"/> (владение у вызывающего) или null с Warn.
    /// </summary>
    public static MMDevice? ResolveMicDevice(string? micDeviceId, LoggingService? logger)
    {
        if (string.IsNullOrWhiteSpace(micDeviceId)) return null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(micDeviceId);
            if (device is { State: DeviceState.Active, DataFlow: DataFlow.Capture })
                return device;
            logger?.Warn(
                $"VoiceDSP: mic-устройство '{micDeviceId}' недоступно (state={device?.State}) — фолбэк на дефолт",
                "Voice");
            device?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            logger?.Warn($"VoiceDSP: mic-устройство '{micDeviceId}' не открылось ({ex.Message}) — фолбэк на дефолт", "Voice");
            return null;
        }
    }

    /// <summary>Communications-дефолтный микрофон (или null, если недоступен).</summary>
    public static MMDevice? GetDefaultCaptureDevice(LoggingService? logger)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch (Exception ex)
        {
            logger?.Warn($"VoiceDSP: default capture endpoint недоступен ({ex.Message})", "Voice");
            return null;
        }
    }

    private static string SafeName(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch { return device.ID; }
    }

    // AUDIOCLIENT_PROPERTIES (audioclient.h), Windows 8+
    [StructLayout(LayoutKind.Sequential)]
    private struct VoiceAudioClientProperties
    {
        public int cbSize;
        public int bIsOffload;
        public int eCategory;
        public int options;
    }

    // IAudioClient2 (726778CD-F60A-4eda-82DE-E47610CD78AA):
    // vtable = 12 методов IAudioClient + IsOffloadCapable + SetClientProperties
    // + SetClientPropertiesDucked. Объявлены все слоты подряд — порядок критичен.
    [ComImport]
    [Guid("726778CD-F60A-4eda-82DE-E47610CD78AA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2Native
    {
        // === IAudioClient ===
        [PreserveSig]
        int Initialize(int shareMode, int streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig]
        int GetBufferSize(out int numBufferFrames);
        [PreserveSig]
        int GetStreamLatency(out long hnsLatency);
        [PreserveSig]
        int GetCurrentPadding(out int numPaddingFrames);
        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, IntPtr ppClosestMatch);
        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig]
        int Start();
        [PreserveSig]
        int Stop();
        [PreserveSig]
        int Reset();
        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService(ref Guid riid, out IntPtr ppv);
        // === IAudioClient2 ===
        [PreserveSig]
        int IsOffloadCapable(int category, out int pbOffloadCapable);
        [PreserveSig]
        int SetClientProperties(ref VoiceAudioClientProperties pProperties);
        [PreserveSig]
        int SetClientPropertiesDucked(ref VoiceAudioClientProperties pProperties);
    }
}
