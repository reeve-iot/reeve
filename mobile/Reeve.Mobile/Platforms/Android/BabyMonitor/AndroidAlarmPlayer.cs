using Android.Content;
using Android.Media;
using Android.OS;
using Reeve.Mobile.Core.BabyMonitor;
using Stream = global::Android.Media.Stream;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidAlarmPlayer(Context context) : IAlarmPlayer
{
    private static readonly TimeSpan PreviewCap = TimeSpan.FromSeconds(3);
    private static readonly long[] VibrationPattern = [0, 800, 400, 800, 1200];

    private readonly object sync = new();
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly Context appContext = context.ApplicationContext ?? context;
    private int generation;
    private bool alarmPlaying;
    private Java.Lang.Runnable? capRunnable;
    private MediaPlayer? media;
    private Vibrator? activeVibrator;
    private AudioFocusRequestClass? focus;

    public bool IsPlaying
    {
        get
        {
            lock (sync)
            {
                return alarmPlaying;
            }
        }
    }

    public void Play(BabyMonitorPhoneSettings settings, TimeSpan maxDuration)
    {
        int mine;
        lock (sync)
        {
            mine = ++generation;
            alarmPlaying = true;
        }

        handler.Post(() => Start(mine, settings, maxDuration, vibrate: true));
    }

    public void Stop()
    {
        int mine;
        lock (sync)
        {
            mine = ++generation;
            alarmPlaying = false;
        }

        handler.Post(() => Halt(mine));
    }

    public void Preview(BabyMonitorPhoneSettings settings)
    {
        int mine;
        lock (sync)
        {
            if (alarmPlaying)
            {
                return;
            }

            mine = ++generation;
        }

        handler.Post(() => Start(mine, settings, PreviewCap, vibrate: settings.Style == AlarmStyle.VibrationOnly));
    }

    private bool Current(int mine)
    {
        lock (sync)
        {
            return mine == generation;
        }
    }

    private void Start(int mine, BabyMonitorPhoneSettings settings, TimeSpan cap, bool vibrate)
    {
        if (!Current(mine))
        {
            return;
        }

        Release();
        try
        {
            var attributes = new AudioAttributes.Builder()!
                .SetUsage(AudioUsageKind.Alarm)!
                .SetContentType(AudioContentType.Sonification)!
                .Build()!;
            if (settings.Style == AlarmStyle.SoundAndVibration && !AlarmVolume.IsMuted(settings.VolumePercent))
            {
                RequestFocus(attributes);
                StartSound(mine, attributes, settings.Sound, GainFor(settings));
            }

            if (vibrate)
            {
                StartVibration(attributes);
            }
        }
        catch (Exception ex)
        {
            BabyMonitorAndroid.Log($"alarm start failed: {ex.GetType().Name}: {ex.Message}");
        }

        capRunnable = new Java.Lang.Runnable(() => Capped(mine));
        handler.PostDelayed(capRunnable, (long)cap.TotalMilliseconds);
    }

    private void Capped(int mine)
    {
        if (!Current(mine))
        {
            return;
        }

        lock (sync)
        {
            alarmPlaying = false;
        }

        Release();
    }

    private void Halt(int mine)
    {
        if (Current(mine))
        {
            Release();
        }
    }

    private void StartSound(int mine, AudioAttributes attributes, AlarmSound sound, float gain)
        => TryNextSource(mine, attributes, SourcesFor(sound).GetEnumerator(), gain);

    private float GainFor(BabyMonitorPhoneSettings settings)
    {
        try
        {
            var audio = (AudioManager?)appContext.GetSystemService(Context.AudioService);
            if (audio is null)
            {
                return 1;
            }

            var lowest = OperatingSystem.IsAndroidVersionAtLeast(28) ? Math.Max(1, audio.GetStreamMinVolume(Stream.Alarm)) : 1;
            return (float)AlarmVolume.Gain(
                settings.VolumePercent,
                audio.GetStreamVolume(Stream.Alarm),
                audio.GetStreamMaxVolume(Stream.Alarm),
                lowest,
                index => DecibelsAt(audio, index));
        }
        catch (Exception ex)
        {
            BabyMonitorAndroid.Log($"alarm gain unreadable, playing at the stream volume: {ex.GetType().Name}");
            return 1;
        }
    }

    private static double? DecibelsAt(AudioManager audio, int index)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            return null;
        }

        try
        {
            return audio.GetStreamVolumeDb(Stream.Alarm, index, (int)AudioDeviceType.BuiltinSpeaker);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void TryNextSource(int mine, AudioAttributes attributes, IEnumerator<global::Android.Net.Uri> sources, float gain)
    {
        while (sources.MoveNext())
        {
            var player = new MediaPlayer();
            try
            {
                player.SetAudioAttributes(attributes);
                player.SetDataSource(appContext, sources.Current);
                player.Looping = true;
                player.Prepared += (_, _) => OnPrepared(mine, player, gain);
                player.Error += (_, args) =>
                {
                    args.Handled = true;
                    OnRefused(mine, player, attributes, sources, gain);
                };
                media = player;
                player.PrepareAsync();
                return;
            }
            catch (Exception ex)
            {
                BabyMonitorAndroid.Log($"alarm sound refused, trying the next: {ex.GetType().Name}");
                media = null;
                player.Release();
            }
        }
    }

    private void OnPrepared(int mine, MediaPlayer player, float gain)
    {
        if (!Current(mine) || !ReferenceEquals(media, player))
        {
            return;
        }

        try
        {
            player.SetVolume(gain, gain);
        }
        catch (Exception ex)
        {
            BabyMonitorAndroid.Log($"alarm gain refused, playing at the stream volume: {ex.GetType().Name}");
        }

        try
        {
            player.Start();
        }
        catch (Exception ex)
        {
            BabyMonitorAndroid.Log($"alarm sound failed to start: {ex.GetType().Name}");
        }
    }

    private void OnRefused(int mine, MediaPlayer player, AudioAttributes attributes, IEnumerator<global::Android.Net.Uri> sources, float gain)
    {
        if (!Current(mine) || !ReferenceEquals(media, player))
        {
            return;
        }

        BabyMonitorAndroid.Log("alarm sound refused, trying the next");
        media = null;
        player.Release();
        TryNextSource(mine, attributes, sources, gain);
    }

    private IEnumerable<global::Android.Net.Uri> SourcesFor(AlarmSound sound)
    {
        if (sound == AlarmSound.SystemAlarm)
        {
            var configured = RingtoneManager.GetActualDefaultRingtoneUri(appContext, RingtoneType.Alarm);
            if (configured is not null)
            {
                yield return configured;
            }

            var fallback = RingtoneManager.GetDefaultUri(RingtoneType.Alarm);
            if (fallback is not null)
            {
                yield return fallback;
            }
        }

        var resource = sound == AlarmSound.Pulse ? Resource.Raw.baby_monitor_pulse : Resource.Raw.baby_monitor_chime;
        yield return global::Android.Net.Uri.Parse($"android.resource://{appContext.PackageName}/{resource}")!;
        if (sound == AlarmSound.Pulse)
        {
            yield return global::Android.Net.Uri.Parse($"android.resource://{appContext.PackageName}/{Resource.Raw.baby_monitor_chime}")!;
        }
    }

    private void StartVibration(AudioAttributes attributes)
    {
        var vibrator = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? ((VibratorManager?)appContext.GetSystemService(Context.VibratorManagerService))?.DefaultVibrator
            : (Vibrator?)appContext.GetSystemService(Context.VibratorService);
        if (vibrator is null || !vibrator.HasVibrator)
        {
            return;
        }

        var effect = VibrationEffect.CreateWaveform(VibrationPattern, 0);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            vibrator.Vibrate(effect!, VibrationAttributes.CreateForUsage((int)VibrationAttributesUsageType.Alarm));
        }
        else
        {
            vibrator.Vibrate(effect, attributes);
        }

        activeVibrator = vibrator;
    }

    private void RequestFocus(AudioAttributes attributes)
    {
        var audio = (AudioManager?)appContext.GetSystemService(Context.AudioService);
        if (audio is null)
        {
            return;
        }

        focus = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient)!.SetAudioAttributes(attributes)!.Build();
        audio.RequestAudioFocus(focus!);
    }

    private void Release()
    {
        if (capRunnable is not null)
        {
            handler.RemoveCallbacks(capRunnable);
            capRunnable = null;
        }

        try
        {
            media?.Stop();
        }
        catch (Exception ex)
        {
            BabyMonitorAndroid.Log($"alarm stop failed: {ex.GetType().Name}");
        }

        media?.Release();
        media = null;
        activeVibrator?.Cancel();
        activeVibrator = null;
        if (focus is not null)
        {
            ((AudioManager?)appContext.GetSystemService(Context.AudioService))?.AbandonAudioFocusRequest(focus);
            focus = null;
        }
    }
}
