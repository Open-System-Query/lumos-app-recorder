using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LUMOS.UI;
using LUMOS.Core;

using LUMOS.Sdk;
namespace LUMOS.App.Recorder;

public sealed record LumosRecordingItem(
    String FileName,
    String FullPath,
    String DisplayTitle,
    Double DurationSeconds,
    Int64 SizeBytes,
    DateTime ModifiedUtc);

/// <summary>
/// 100% Pure .NET 11 NativeAOT Voice Recorder application for LUMOS OS.
/// Hardware-agnostic ALSA PCM capture driven by LumosAudioHal (supporting single-mic generic
/// ALSA devices and multi-mic/stereo BSP profiles such as Lumia 1520 HAAC DMICs), paired with
/// real-time DC blocking + noise-gated AGC + soft-knee peak limiting (LumosAudioDsp),
/// live waveform &amp; dBFS metering, mono/stereo 48 kHz WAV export, playback, rename, and delete.
/// </summary>
public sealed class LumosRecorderApp : IDisposable
{
    private const String RecordingsDir = "/data/lumos/Recordings";
    private const Int32 SampleRate = 48000;
    private const Int32 MaxRecordingSeconds = 600; // 10 minutes cap
    private const Int32 WaveBarCount = 56;

    private readonly ILumosAppContext _rt;
    private readonly ILumosAudioPlayer _player;
    private readonly Object _recLock = new();
    private readonly List<Int16[]> _chunks = [];
    private readonly Single[] _waveBars = new Single[WaveBarCount];
    private readonly List<LumosRecordingItem> _recordings = [];

    private Int32 _tab; // 0=Record, 1=Recordings
    private Int32 _micProfileIdx; // Index into LumosAudioHal.ActiveProfile.Microphones
    private Boolean _autoGainEnabled = true; // true = Real-Time AGC + Soft Limiter (default), false = Concert / Raw HAAC
    private Int32 _activeOutChannels = 1;
    private Single _liveAgcGainDb;
    private Boolean _overflowOpen;
    private LumuiConfirmDialog? _confirm;

    // Live capture thread state
    private Thread? _captureThread;
    private volatile Boolean _stopCapture;
    private volatile Boolean _isRecording;
    private volatile Boolean _isPaused;
    private volatile Boolean _hasLiveUpdate;
    private Int32 _capturedFrames;
    private Single _livePeakNorm;
    private Single _liveRmsDb = -60.0f;
    private Int32 _waveHead;
    private String _captureDeviceName = String.Empty;
    private String _statusMessage = String.Empty;
    private Int64 _statusExpireMs;
    private Boolean _hasCaptureHw;

    // Library / playback / rename state
    private Int32 _selectedIdx = -1;
    private String _playingPath = String.Empty;
    private Int32 _listScrollPx;
    private Int32 _listContentH;
    private Int32 _listViewH;
    private Boolean _renameOpen;
    private String _renameTargetPath = String.Empty;
    private String _renameDraft = String.Empty;
    private Boolean _renameKeyboardOpen;

    private AudioMicProfile ActiveMic
    {
        get
        {
            IReadOnlyList<AudioMicProfile> mics = LumosAudioHal.ActiveProfile.Microphones;
            Int32 idx = Math.Clamp(_micProfileIdx, 0, Math.Max(0, mics.Count - 1));
            return mics[idx];
        }
    }

    public Boolean NeedsPeriodicTick =>
        _isRecording ||
        _player.IsPlaying ||
        _statusExpireMs > Environment.TickCount64;

    public Boolean ConsumeDirty()
    {
        if (!_hasLiveUpdate) return false;
        _hasLiveUpdate = false;
        return true;
    }

    public LumosRecorderApp(ILumosAppContext rt)
    {
        _rt = rt;
        _player = rt.Audio.CreatePlayer();
        _hasCaptureHw = _rt.Audio.HasCaptureHardware;
        ScanRecordings();
    }

    public void Tick()
    {
        if (_player.ConsumeNaturalCompletion())
        {
            _playingPath = String.Empty;
            _hasLiveUpdate = true;
        }
    }

    public Boolean OnHardwareBack()
    {
        if (_confirm is not null)
        {
            _confirm = null;
            return true;
        }

        if (_overflowOpen)
        {
            _overflowOpen = false;
            return true;
        }

        if (_renameOpen)
        {
            if (_renameKeyboardOpen)
            {
                _renameKeyboardOpen = false;
                return true;
            }

            _renameOpen = false;
            return true;
        }

        if (_tab != 0)
        {
            _tab = 0;
            _listScrollPx = 0;
            return true;
        }

        return false;
    }

    public void Scroll(Int32 deltaY)
    {
        if (_tab == 1 && !_renameOpen)
        {
            Int32 viewH = _listViewH > 0 ? _listViewH : Math.Max(_rt.Display.Canvas.Sc(140), _rt.Display.Canvas.Height - _rt.Display.NavBarHeight - LumuiChrome.AppBarHeight(_rt.Display.Canvas) - LumuiChrome.StatusBarHeight(_rt.Display.Canvas));
            Int32 maxScroll = Math.Max(0, _listContentH - viewH);
            _listScrollPx = Math.Clamp(_listScrollPx + deltaY, 0, maxScroll);
        }
    }

    public Boolean HandleAction(LiteAction action, Int32 param, String? strParam)
    {
        if (_confirm is not null)
        {
            if (action == LiteAction.ConfirmCancel)
            {
                _confirm = null;
                return true;
            }

            if (action == LiteAction.ConfirmAccept)
            {
                _confirm = null;
                DeleteSelectedRecording();
                return true;
            }

            return true;
        }

        switch (action)
        {
            case LiteAction.AppBarToggleOverflow:
                _overflowOpen = !_overflowOpen;
                return true;

            case LiteAction.RecorderTab:
                _overflowOpen = false;
                _renameOpen = false;
                _renameKeyboardOpen = false;
                _tab = Math.Clamp(param, 0, 1);
                if (_tab == 1)
                {
                    ScanRecordings();
                }

                return true;

            case LiteAction.RecorderToggleRecord:
                _overflowOpen = false;
                if (!_isRecording)
                {
                    StartCapture();
                }
                else
                {
                    _isPaused = !_isPaused;
                    ShowStatus(_isPaused ? "Recording paused" : "Recording resumed");
                }

                return true;

            case LiteAction.RecorderStopSave:
                _overflowOpen = false;
                StopAndSaveCapture();
                return true;

            case LiteAction.RecorderDiscard:
                _overflowOpen = false;
                DiscardCapture();
                return true;

            case LiteAction.RecorderCycleGain:
                _overflowOpen = false;
                _autoGainEnabled = param >= 0 ? (param == 0) : !_autoGainEnabled;
                AudioMicProfile gMic = ActiveMic;
                Int32 targetHwDb = _autoGainEnabled ? gMic.HwGainAutoDb : gMic.HwGainRawDb;
                _rt.Audio.SetMicCaptureGain(targetHwDb);
                String rawModeName = LumosAudioHal.ActiveProfile.HasHighSplCapsules ? "Concert" : "Raw";
                ShowStatus(_autoGainEnabled ? LumuiLocale.T("Auto level on") : LumuiLocale.T(rawModeName));
                return true;

            case LiteAction.RecorderSelectMic:
            {
                _overflowOpen = false;
                IReadOnlyList<AudioMicProfile> mics = LumosAudioHal.ActiveProfile.Microphones;
                if (mics.Count <= 1) return true;
                if (_isRecording)
                {
                    ShowStatus("Stop recording to switch microphone");
                    return true;
                }

                _micProfileIdx = (param >= 0 && param < mics.Count)
                    ? param
                    : ((_micProfileIdx + 1) % mics.Count);
                AudioMicProfile selMic = ActiveMic;
                ShowStatus($"Mic: {selMic.Description}");
                return true;
            }

            case LiteAction.RecorderSelect:
                _overflowOpen = false;
                if (param >= 0 && param < _recordings.Count)
                {
                    if (_selectedIdx == param)
                    {
                        TogglePlaySelected();
                    }
                    else
                    {
                        _selectedIdx = param;
                    }
                }

                return true;

            case LiteAction.RecorderTogglePlay:
                _overflowOpen = false;
                TogglePlaySelected();
                return true;

            case LiteAction.RecorderRenameStart:
                _overflowOpen = false;
                BeginRenameSelected();
                return true;

            case LiteAction.RecorderRenameFocus:
                _renameKeyboardOpen = true;
                return true;

            case LiteAction.RecorderRenameCommit:
                _renameKeyboardOpen = false;
                CommitRename();
                return true;

            case LiteAction.RecorderRenameCancel:
                _renameKeyboardOpen = false;
                _renameOpen = false;
                return true;

            case LiteAction.RecorderDeleteRequest:
                _overflowOpen = false;
                RequestDeleteSelected();
                return true;

            case LiteAction.RecorderRefresh:
                _overflowOpen = false;
                _hasCaptureHw = _rt.Audio.HasCaptureHardware;
                ScanRecordings();
                ShowStatus($"Found {_recordings.Count} recording{(_recordings.Count == 1 ? String.Empty : "s")}");
                return true;

            case LiteAction.KeyChar:
                if (_renameOpen && _renameKeyboardOpen && !String.IsNullOrEmpty(strParam) && _renameDraft.Length < 48)
                {
                    _renameDraft += strParam;
                }

                return true;

            case LiteAction.KeyBackspace:
                if (_renameOpen && _renameKeyboardOpen && _renameDraft.Length > 0)
                {
                    _renameDraft = _renameDraft[..^1];
                }

                return true;

            case LiteAction.KeyEnter:
                if (_renameOpen)
                {
                    _renameKeyboardOpen = false;
                    CommitRename();
                }

                return true;

            default:
                return false;
        }
    }

    private void StartCapture()
    {
        if (!_rt.System.Permissions.IsGranted("recorder", LumosPermission.HardwareAudio))
        {
            ShowStatus("Audio permission is disabled");
            return;
        }

        // Stop any active playback before opening capture stream
        StopPlayback();

        lock (_recLock)
        {
            _chunks.Clear();
            Array.Clear(_waveBars, 0, _waveBars.Length);
            _waveHead = 0;
            _capturedFrames = 0;
            _livePeakNorm = 0.0f;
            _liveRmsDb = -60.0f;
            _liveAgcGainDb = 0.0f;
            _activeOutChannels = ActiveMic.OutputChannels;
        }

        _stopCapture = false;
        _isPaused = false;
        _isRecording = true;

        _captureThread = new Thread(CaptureWorker)
        {
            IsBackground = true,
            Name = "lumos-alsa-rec"
        };
        _captureThread.Start();
    }

    private void CaptureWorker()
    {
        AudioMicProfile mic = ActiveMic;
        Int32 initHwGain = _autoGainEnabled ? mic.HwGainAutoDb : mic.HwGainRawDb;
        Int32 fd = _rt.Audio.OpenCapturePcm(
            mic,
            initHwGain,
            out Int32 hwChannels,
            out UInt32 periodFrames,
            out String usedDev,
            out String diag);

        if (fd < 0)
        {
            _isRecording = false;
            _isPaused = false;
            _hasCaptureHw = false;
            ShowStatus(String.IsNullOrWhiteSpace(diag) ? "Microphone hardware unavailable" : diag.Split('\n')[0].Trim());
            _hasLiveUpdate = true;
            return;
        }

        Int32 outChannels = (mic.Route == AudioChannelRoute.Stereo && hwChannels >= 2) ? 2 : 1;
        AudioChannelRoute effectiveRoute = (hwChannels < 2 && mic.Route != AudioChannelRoute.Channel0)
            ? AudioChannelRoute.Channel0
            : mic.Route;
        _activeOutChannels = outChannels;

        _hasCaptureHw = true;
        _captureDeviceName = usedDev;
        ShowStatus($"Recording · {mic.ShortLabel}");
        _hasLiveUpdate = true;

        Int32 readFrames = (Int32)Math.Clamp(periodFrames, 512U, 2048U);
        Int16[] hwBuf = new Int16[readFrames * hwChannels];
        Int16[] dspBuf = new Int16[readFrames * outChannels];
        LumosAudioDsp dsp = new(SampleRate, outChannels, agcEnabled: _autoGainEnabled);
        Int32 maxFrames = SampleRate * MaxRecordingSeconds;

        try
        {
            while (!_stopCapture)
            {
                Int32 gotFrames = _rt.Audio.ReadCaptureFrames(fd, hwBuf, readFrames, out Int32 err, hwChannels);
                if (gotFrames < 0)
                {
                    ShowStatus($"Capture read stopped (errno={err})");
                    break;
                }

                if (gotFrames == 0)
                {
                    continue;
                }

                if (_isPaused)
                {
                    _livePeakNorm = 0.0f;
                    _liveRmsDb = -60.0f;
                    _hasLiveUpdate = true;
                    continue;
                }

                dsp.AgcEnabled = _autoGainEnabled;
                Int32 outSamples = dsp.ProcessBlock(
                    hwBuf.AsSpan(0, gotFrames * hwChannels),
                    gotFrames,
                    hwChannels,
                    effectiveRoute,
                    dspBuf.AsSpan(0, gotFrames * outChannels),
                    out Single db,
                    out Single normPeak);

                Single dbBar = Math.Clamp((db + 56.0f) / 52.0f, 0.05f, 1.0f);
                Single barVal = Math.Clamp(Math.Max(dbBar, normPeak * 0.90f), 0.05f, 1.0f);

                Int16[] copy = new Int16[outSamples];
                Array.Copy(dspBuf, 0, copy, 0, outSamples);

                Boolean hitLimit = false;
                lock (_recLock)
                {
                    _chunks.Add(copy);
                    _capturedFrames += gotFrames;
                    _livePeakNorm = normPeak;
                    _liveRmsDb = db;
                    _liveAgcGainDb = dsp.CurrentGainDb;
                    _waveBars[_waveHead] = barVal;
                    _waveHead = (_waveHead + 1) % WaveBarCount;
                    hitLimit = _capturedFrames >= maxFrames;
                }

                _hasLiveUpdate = true;
                if (hitLimit)
                {
                    ShowStatus("Maximum 10 minute duration reached");
                    break;
                }
            }
        }
        finally
        {
            _rt.Audio.CloseCapturePcm(fd);
            _isRecording = false;
            _isPaused = false;
            _livePeakNorm = 0.0f;
            _hasLiveUpdate = true;
        }
    }

    private void StopCaptureThread()
    {
        _stopCapture = true;
        Thread? t = _captureThread;
        _captureThread = null;
        if (t is not null && t.IsAlive)
        {
            try { t.Join(700); } catch { }
        }

        _isRecording = false;
        _isPaused = false;
    }

    private void StopAndSaveCapture()
    {
        StopCaptureThread();

        if (!_rt.System.Permissions.IsGranted("recorder", LumosPermission.StorageMedia))
        {
            ShowStatus("Media storage permission required to save");
            return;
        }

        Int16[] flat;
        Int32 totalFrames;
        Int32 channels;
        lock (_recLock)
        {
            totalFrames = _capturedFrames;
            channels = Math.Clamp(_activeOutChannels, 1, 2);
            if (totalFrames <= 0)
            {
                ShowStatus("Nothing recorded yet");
                return;
            }

            Int32 totalSamples = totalFrames * channels;
            flat = new Int16[totalSamples];
            Int32 offset = 0;
            for (Int32 i = 0; i < _chunks.Count; i++)
            {
                Int16[] c = _chunks[i];
                Int32 n = Math.Min(c.Length, totalSamples - offset);
                Array.Copy(c, 0, flat, offset, n);
                offset += n;
            }

            _chunks.Clear();
            _capturedFrames = 0;
            Array.Clear(_waveBars, 0, _waveBars.Length);
            _waveHead = 0;
            _liveRmsDb = -60.0f;
        }

        DateTime now = LumosClockSettings.GetLocalNow();
        String fileName = $"REC_{now:yyyyMMdd_HHmmss}.wav";
        String outPath = Path.Combine(RecordingsDir, fileName);
        if (_rt.Audio.WritePcm48kWav(outPath, flat, flat.Length, channels))
        {
            Double secs = (Double)totalFrames / SampleRate;
            LumosTimelineStore.AppendEvent("recorder", "Recorder", "Voice note saved", $"{fileName} · {FormatDuration(secs)}");
            ScanRecordings();
            _selectedIdx = _recordings.FindIndex(r => r.FullPath.Equals(outPath, StringComparison.Ordinal));
            _tab = 1;
            ShowStatus($"Saved {fileName}");
        }
        else
        {
            ShowStatus("Could not write recording file");
        }
    }

    private void DiscardCapture()
    {
        StopCaptureThread();
        lock (_recLock)
        {
            _chunks.Clear();
            _capturedFrames = 0;
            Array.Clear(_waveBars, 0, _waveBars.Length);
            _waveHead = 0;
            _livePeakNorm = 0.0f;
            _liveRmsDb = -60.0f;
        }

        ShowStatus("Recording discarded");
    }

    private void TogglePlaySelected()
    {
        if (_selectedIdx < 0 || _selectedIdx >= _recordings.Count)
        {
            if (_recordings.Count > 0)
            {
                _selectedIdx = 0;
            }
            else
            {
                return;
            }
        }

        LumosRecordingItem item = _recordings[_selectedIdx];
        if (_player.IsPlaying && _playingPath.Equals(item.FullPath, StringComparison.Ordinal))
        {
            StopPlayback();
            return;
        }

        if (_isRecording)
        {
            ShowStatus("Stop recording before playing back");
            return;
        }

        if (!_rt.System.Permissions.IsGranted("recorder", LumosPermission.HardwareAudio))
        {
            ShowStatus("Audio permission is disabled");
            return;
        }

        if (_player.StartWav(item.FullPath, () => _rt.Audio.VolumePercent))
        {
            _playingPath = item.FullPath;
        }
        else
        {
            _playingPath = String.Empty;
            ShowStatus("Could not play recording");
        }
    }

    private void StopPlayback()
    {
        _player.Stop();
        _playingPath = String.Empty;
    }

    private void BeginRenameSelected()
    {
        if (_selectedIdx < 0 || _selectedIdx >= _recordings.Count) return;
        LumosRecordingItem item = _recordings[_selectedIdx];
        _renameTargetPath = item.FullPath;
        _renameDraft = Path.GetFileNameWithoutExtension(item.FileName);
        _renameOpen = true;
        _renameKeyboardOpen = true;
    }

    private void CommitRename()
    {
        if (String.IsNullOrEmpty(_renameTargetPath) || !File.Exists(_renameTargetPath))
        {
            _renameOpen = false;
            return;
        }

        String cleaned = SanitizeFileStem(_renameDraft);
        if (String.IsNullOrEmpty(cleaned))
        {
            ShowStatus("Name cannot be empty");
            return;
        }

        String newPath = Path.Combine(RecordingsDir, $"{cleaned}.wav");
        if (newPath.Equals(_renameTargetPath, StringComparison.Ordinal))
        {
            _renameOpen = false;
            return;
        }

        if (File.Exists(newPath))
        {
            ShowStatus("A recording with that name already exists");
            return;
        }

        try
        {
            if (_playingPath.Equals(_renameTargetPath, StringComparison.Ordinal))
            {
                StopPlayback();
            }

            File.Move(_renameTargetPath, newPath);
            _renameOpen = false;
            ScanRecordings();
            _selectedIdx = _recordings.FindIndex(r => r.FullPath.Equals(newPath, StringComparison.Ordinal));
            ShowStatus($"Renamed to {cleaned}");
        }
        catch
        {
            ShowStatus("Could not rename recording");
        }
    }

    private void RequestDeleteSelected()
    {
        if (_selectedIdx < 0 || _selectedIdx >= _recordings.Count) return;
        LumosRecordingItem item = _recordings[_selectedIdx];
        _confirm = new LumuiConfirmDialog(
            Title: $"Delete {item.DisplayTitle}?",
            Message: "This voice recording will be permanently removed from your device.",
            ConfirmLabel: "Delete",
            ConfirmGlyph: LumuiDesignTokens.Glyphs.Trash,
            IsDanger: true,
            ConfirmAction: LiteAction.ConfirmAccept);
    }

    private void DeleteSelectedRecording()
    {
        if (_selectedIdx < 0 || _selectedIdx >= _recordings.Count) return;
        LumosRecordingItem item = _recordings[_selectedIdx];
        try
        {
            if (_playingPath.Equals(item.FullPath, StringComparison.Ordinal))
            {
                StopPlayback();
            }

            if (File.Exists(item.FullPath))
            {
                File.Delete(item.FullPath);
            }

            ShowStatus($"Deleted {item.DisplayTitle}");
        }
        catch
        {
            ShowStatus("Could not delete recording");
        }

        ScanRecordings();
    }

    private void ScanRecordings()
    {
        String? prevSelected = (_selectedIdx >= 0 && _selectedIdx < _recordings.Count)
            ? _recordings[_selectedIdx].FullPath
            : null;

        _recordings.Clear();
        try
        {
            if (!Directory.Exists(RecordingsDir))
            {
                _selectedIdx = -1;
                return;
            }

            String[] files = Directory.GetFiles(RecordingsDir, "*.wav");
            for (Int32 i = 0; i < files.Length; i++)
            {
                FileInfo fi = new(files[i]);
                Double dur = ReadWavDurationSeconds(fi.FullName, fi.Length);
                String stem = Path.GetFileNameWithoutExtension(fi.Name);
                _recordings.Add(new LumosRecordingItem(
                    FileName: fi.Name,
                    FullPath: fi.FullName,
                    DisplayTitle: stem.Replace('_', ' '),
                    DurationSeconds: dur,
                    SizeBytes: fi.Length,
                    ModifiedUtc: fi.LastWriteTimeUtc));
            }

            _recordings.Sort((a, b) => b.ModifiedUtc.CompareTo(a.ModifiedUtc));
            if (!String.IsNullOrEmpty(prevSelected))
            {
                _selectedIdx = _recordings.FindIndex(r => r.FullPath.Equals(prevSelected, StringComparison.Ordinal));
            }

            if (_selectedIdx < 0 && _recordings.Count > 0)
            {
                _selectedIdx = 0;
            }
            else if (_selectedIdx >= _recordings.Count)
            {
                _selectedIdx = _recordings.Count - 1;
            }
        }
        catch
        {
            _selectedIdx = -1;
        }
    }

    private void ShowStatus(String message)
    {
        _statusMessage = message;
        _statusExpireMs = Environment.TickCount64 + 2800;
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        if (!_rt.System.Permissions.IsGranted("recorder", LumosPermission.HardwareAudio))
        {
            Int32 py = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "AUDIO", "Recorder");
            fb.FillRect(pad, py + fb.Sc(8), fw, fb.Sc(132), th.Surface);
            fb.FillRect(pad, py + fb.Sc(8), fb.Sc(4), fb.Sc(132), th.Danger);
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(40), "Audio access disabled", fb.Sc(18), 2, th.Ink, fw - fb.Sc(32));
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(68), "Enable audio permission in Settings → Permissions.", fb.Sc(12), 0, th.Ink2, fw - fb.Sc(32));
            LumuiChrome.DrawIconLabelButton(fb, hits, pad + fb.Sc(16), py + fb.Sc(86), fb.Sc(182), fb.Sc(38), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), LumuiDesignTokens.Glyphs.Shield, 3, "Open permissions", LiteAction.PermJumpSettings);
            return;
        }

        if (_renameOpen)
        {
            RenderRenameSheet(fb, hits, th, barH, navH, pad, fw);
            return;
        }

        String recLabel = _recordings.Count > 0 ? $"Recordings ({_recordings.Count})" : "Recordings";
        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 contentBottom = fb.Height - navH - appBarH;

        if (_tab == 0)
        {
            Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "AUDIO", "Recorder");
            y = LumuiChrome.DrawPivotHeader(fb, hits, th, y, ["Record", recLabel], _tab, LiteAction.RecorderTab);
            RenderRecordPivot(fb, hits, th, pad, fw, y, contentBottom);
            RenderRecordAppBar(fb, hits, th, navH);
        }
        else
        {
            fb.SetClip(0, barH, fb.Width, contentBottom);
            Int32 startY = barH - _listScrollPx;
            Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, startY, "AUDIO", "Recorder", clipTopMinY: barH);
            y = LumuiChrome.DrawPivotHeader(fb, hits, th, y, ["Record", recLabel], _tab, LiteAction.RecorderTab, clipTopMinY: barH, clipBotMaxY: contentBottom);
            Int32 endY = RenderLibraryPivot(fb, hits, th, pad, fw, y, barH, contentBottom);
            _listContentH = Math.Max(0, (endY - startY) + fb.Sc(10));
            _listViewH = Math.Max(1, contentBottom - barH);
            LumuiChrome.DrawScrollbar(fb, th, barH, contentBottom, _listContentH, _listScrollPx);
            fb.ResetClip();
            RenderLibraryAppBar(fb, hits, th, navH);
        }

        if (_statusExpireMs > Environment.TickCount64 && !String.IsNullOrEmpty(_statusMessage))
        {
            Int32 pillY = contentBottom - fb.Sc(42);
            fb.FillRect(pad, pillY, fw, fb.Sc(32), th.Surface2);
            fb.FillRect(pad, pillY, fb.Sc(3), fb.Sc(32), th.Accent);
            fb.DrawText(pad + fb.Sc(12), pillY + fb.Sc(21), _statusMessage, fb.Sc(12), 1, th.Ink, fw - fb.Sc(20));
        }

        if (_confirm is not null)
        {
            LumuiChrome.DrawConfirmSheet(fb, hits, th, navH, _confirm);
        }
    }

    private void RenderRecordPivot(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 bottomY)
    {
        Int32 frames;
        Single rmsDb;
        Single agcDb;
        Single[] bars = new Single[WaveBarCount];
        Int32 head;
        lock (_recLock)
        {
            frames = _capturedFrames;
            rmsDb = _liveRmsDb;
            agcDb = _liveAgcGainDb;
            head = _waveHead;
            Array.Copy(_waveBars, bars, WaveBarCount);
        }

        AudioHalProfile hal = LumosAudioHal.ActiveProfile;
        AudioMicProfile mic = ActiveMic;
        Boolean multiMic = hal.Microphones.Count > 1;
        Double elapsedSec = (Double)frames / SampleRate;
        Int32 cx = fb.Width / 2;

        // Large editorial tabular timer
        Int32 timerY = topY + fb.Sc(52);
        String timerStr = FormatTimerTenths(elapsedSec);
        Int32 timerPx = fb.Sc(50);
        Int32 tw = fb.MeasureText(timerStr, timerPx, 2);
        fb.DrawText(cx - (tw / 2), timerY, timerStr, timerPx, 2, th.Ink, fw);

        // Hardware-agnostic state subtitle (driven by device HAL descriptor)
        String chTag = (_isRecording ? _activeOutChannels : mic.OutputChannels) == 2 ? LumuiLocale.T("Stereo") : LumuiLocale.T("Mono");
        String stateText = _isRecording
            ? (_isPaused ? LumuiLocale.T("Paused · tap Record to resume") : $"{LumuiLocale.T("Recording")} · {mic.ShortLabel}")
            : (frames > 0
                ? $"{FormatDuration(elapsedSec)} · {LumuiLocale.T("Ready")}"
                : (_hasCaptureHw ? $"{LumuiLocale.T("Ready")} · {mic.Description}" : LumuiLocale.T("Microphone unavailable")));
        Int32 stW = fb.MeasureText(stateText, fb.Sc(12.5f), 0);
        fb.DrawText(Math.Max(pad, cx - (stW / 2)), timerY + fb.Sc(24), stateText, fb.Sc(12.5f), 0, _isRecording && !_isPaused ? th.InkAccent : th.Ink2, fw);

        // Real-time 56-bar waveform card (100% live PCM samples)
        Int32 waveY = timerY + fb.Sc(42);
        Int32 reserveBelow = multiMic ? fb.Sc(236) : fb.Sc(188);
        Int32 waveH = Math.Min(fb.Sc(136), Math.Max(fb.Sc(88), (bottomY - waveY) - reserveBelow));
        fb.FillRect(pad, waveY, fw, waveH, th.Surface);
        fb.StrokeRect(pad, waveY, fw, waveH, fb.Sc(1.0f), th.Hairline);

        Int32 midY = waveY + (waveH / 2);
        fb.FillRect(pad + fb.Sc(12), midY, fw - fb.Sc(24), 1, th.Hairline);

        Int32 innerPad = fb.Sc(14);
        Int32 plotW = fw - (innerPad * 2);
        Single step = (Single)plotW / WaveBarCount;
        Int32 barW = Math.Max(2, (Int32)(step * 0.62f));
        Int32 maxHalfH = (waveH / 2) - fb.Sc(14);

        for (Int32 i = 0; i < WaveBarCount; i++)
        {
            Int32 ringIdx = (head + i) % WaveBarCount;
            Single v = bars[ringIdx];
            Int32 bx = pad + innerPad + (Int32)(i * step);
            if (v > 0.001f)
            {
                Int32 hh = Math.Max(fb.Sc(2), (Int32)(v * maxHalfH));
                UInt32 barCol = _isRecording && !_isPaused ? th.Accent : th.Ink2;
                fb.FillRect(bx, midY - hh, barW, hh * 2, barCol);
            }
            else
            {
                fb.FillRect(bx, midY - 1, barW, 2, th.Hairline);
            }
        }

        // Waveform level caption
        Int32 capY = waveY + waveH + fb.Sc(16);
        String agcTag = _autoGainEnabled
            ? LumuiLocale.T("Auto level")
            : LumuiLocale.T(hal.HasHighSplCapsules ? "Concert" : "Raw");
        fb.DrawText(pad, capY, LumuiText.Eyebrow($"{agcTag}  ·  {chTag}"), fb.Sc(9.5f), 1, th.Ink2, fw);

        Int32 rowY = capY + fb.Sc(12);
        Int32 segH = fb.Sc(36);
        Int32 gap = fb.Sc(8);

        // Multi-microphone selector (only rendered when the device HAL exposes >1 microphone!)
        if (multiMic)
        {
            Int32 mCount = hal.Microphones.Count;
            Int32 mW = (fw - (gap * (mCount - 1))) / mCount;
            for (Int32 m = 0; m < mCount; m++)
            {
                Boolean active = m == _micProfileIdx;
                Int32 mx = pad + (m * (mW + gap));
                UInt32 bg = active ? th.Surface2 : th.Surface;
                UInt32 border = active ? th.Accent : th.Hairline;
                LiteUiPrimitives.DrawButton(fb, hits, mx, rowY, mW, segH, bg, border, active ? th.Ink : th.Ink2, hal.Microphones[m].ShortLabel, fb.Sc(11.0f), active ? 1 : 0, LiteAction.RecorderSelectMic, m);
            }

            rowY += segH + fb.Sc(8);
        }

        // Dynamic Level Mode selector: Auto level vs Concert / Raw
        Int32 modeW = (fw - gap) / 2;
        String rawBtnLabel = hal.HasHighSplCapsules ? "Concert" : "Raw";
        LiteUiPrimitives.DrawButton(
            fb, hits, pad, rowY, modeW, segH,
            _autoGainEnabled ? th.Surface2 : th.Surface,
            _autoGainEnabled ? th.Accent : th.Hairline,
            _autoGainEnabled ? th.Ink : th.Ink2,
            "Auto level", fb.Sc(11.0f), _autoGainEnabled ? 1 : 0, LiteAction.RecorderCycleGain, 0);
        LiteUiPrimitives.DrawButton(
            fb, hits, pad + modeW + gap, rowY, modeW, segH,
            !_autoGainEnabled ? th.Surface2 : th.Surface,
            !_autoGainEnabled ? th.Accent : th.Hairline,
            !_autoGainEnabled ? th.Ink : th.Ink2,
            rawBtnLabel, fb.Sc(11.0f), !_autoGainEnabled ? 1 : 0, LiteAction.RecorderCycleGain, 1);

        // Tactile Primary Record / Pause Circle + Save Circle
        Int32 ctrlCy = Math.Min(bottomY - fb.Sc(58), rowY + segH + fb.Sc(58));
        Int32 recR = fb.Sc(36);
        fb.CircleOutline(cx, ctrlCy, recR, fb.Sc(2.6f), _isRecording ? th.Danger : th.Ink);
        if (_isRecording && !_isPaused)
        {
            fb.FillCircle(cx, ctrlCy, recR - fb.Sc(6), th.Danger);
            fb.DrawGlyphCentered(cx, ctrlCy, LumuiDesignTokens.Glyphs.Pause, fb.Sc(20), 3, FramebufferCanvas.Hex(0xFFFFFF));
        }
        else if (_isRecording && _isPaused)
        {
            fb.FillCircle(cx, ctrlCy, recR - fb.Sc(6), th.Accent);
            fb.DrawGlyphCentered(cx, ctrlCy, LumuiDesignTokens.Glyphs.Microphone, fb.Sc(20), 3, FramebufferCanvas.Hex(0xFFFFFF));
        }
        else
        {
            fb.FillCircle(cx, ctrlCy, fb.Sc(14), th.Danger);
        }

        LiteUiPrimitives.AddHit(fb, hits, cx - recR - fb.Sc(8), ctrlCy - recR - fb.Sc(8), (recR * 2) + fb.Sc(16), (recR * 2) + fb.Sc(16), LiteAction.RecorderToggleRecord);

        // Flanking Save & Discard circles when samples exist
        if (_isRecording || frames > 0)
        {
            Int32 sideR = fb.Sc(24);
            Int32 leftCx = cx - recR - fb.Sc(54);
            Int32 rightCx = cx + recR + fb.Sc(54);

            fb.CircleOutline(leftCx, ctrlCy, sideR, fb.Sc(1.6f), th.Ink2);
            fb.DrawGlyphCentered(leftCx, ctrlCy, LumuiDesignTokens.Glyphs.Trash, fb.Sc(15), 3, th.Ink);
            LiteUiPrimitives.AddHit(fb, hits, leftCx - sideR - fb.Sc(6), ctrlCy - sideR - fb.Sc(6), (sideR * 2) + fb.Sc(12), (sideR * 2) + fb.Sc(12), LiteAction.RecorderDiscard);

            fb.CircleOutline(rightCx, ctrlCy, sideR, fb.Sc(1.6f), th.Ink);
            fb.DrawGlyphCentered(rightCx, ctrlCy, LumuiDesignTokens.Glyphs.Check, fb.Sc(16), 3, th.Ink);
            LiteUiPrimitives.AddHit(fb, hits, rightCx - sideR - fb.Sc(6), ctrlCy - sideR - fb.Sc(6), (sideR * 2) + fb.Sc(12), (sideR * 2) + fb.Sc(12), LiteAction.RecorderStopSave);
        }
    }

    private Int32 RenderLibraryPivot(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 clipTop, Int32 bottomY)
    {
        Int32 y = topY + fb.Sc(4);

        // Now playing scrubber card when a recording is actively playing
        if (_player.IsPlaying && !String.IsNullOrEmpty(_playingPath))
        {
            Int32 cardH = fb.Sc(72);
            if (y + cardH >= clipTop && y <= bottomY)
            {
                fb.FillRect(pad, y, fw, cardH, th.Surface);
                fb.FillRect(pad, y, fb.Sc(3), cardH, th.Accent);

                String title = Path.GetFileNameWithoutExtension(_playingPath).Replace('_', ' ');
                Double el = _player.ElapsedSeconds;
                Double dur = Math.Max(0.1, _player.DurationSeconds);
                Double pct = Math.Clamp(el / dur, 0.0, 1.0);

                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(22), LumuiText.Eyebrow("NOW PLAYING"), fb.Sc(9.0f), 1, th.InkAccent, fw - fb.Sc(80));
                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(42), title, fb.Sc(15), 1, th.Ink, fw - fb.Sc(100));

                String timeTxt = $"{FormatDuration(el)} / {FormatDuration(dur)}";
                Int32 ttw = fb.MeasureText(timeTxt, fb.Sc(11), 0);
                fb.DrawText(pad + fw - ttw - fb.Sc(12), y + fb.Sc(42), timeTxt, fb.Sc(11), 0, th.Ink2, ttw + 8);

                Int32 barY = y + fb.Sc(56);
                Int32 barW = fw - fb.Sc(28);
                fb.FillRect(pad + fb.Sc(14), barY, barW, fb.Sc(4), th.Hairline);
                fb.FillRect(pad + fb.Sc(14), barY, (Int32)(barW * pct), fb.Sc(4), th.Accent);
            }

            y += cardH + fb.Sc(12);
        }

        if (_recordings.Count == 0)
        {
            Int32 cy = Math.Max(clipTop, y) + ((bottomY - Math.Max(clipTop, y)) / 2) - fb.Sc(20);
            Int32 cx = fb.Width / 2;
            fb.DrawGlyphCentered(cx, cy - fb.Sc(22), LumuiDesignTokens.Glyphs.Microphone, fb.Sc(28), 3, th.Ink2);
            String emptyTitle = "No recordings yet";
            Int32 etw = fb.MeasureText(emptyTitle, fb.Sc(18), 2);
            fb.DrawText(cx - (etw / 2), cy + fb.Sc(16), emptyTitle, fb.Sc(18), 2, th.Ink, fw);
            String emptySub = "Switch to Record and tap the mic button to capture a voice note.";
            Int32 esw = fb.MeasureText(emptySub, fb.Sc(12), 0);
            fb.DrawText(Math.Max(pad, cx - (esw / 2)), cy + fb.Sc(40), emptySub, fb.Sc(12), 0, th.Ink2, fw);
            return y;
        }

        Int32 rowH = fb.Sc(64);
        Int32 rowGap = fb.Sc(6);
        Int32 drawY = y;

        for (Int32 i = 0; i < _recordings.Count; i++)
        {
            Int32 ry = drawY + (i * (rowH + rowGap));
            if (ry + rowH < clipTop || ry >= bottomY) continue;

            LumosRecordingItem item = _recordings[i];
            Boolean selected = i == _selectedIdx;
            Boolean playing = _player.IsPlaying && _playingPath.Equals(item.FullPath, StringComparison.Ordinal);

            fb.FillRect(pad, ry, fw, rowH, selected ? th.Surface2 : th.Surface);
            if (selected || playing)
            {
                fb.FillRect(pad, ry, fb.Sc(3), rowH, th.Accent);
            }

            Int32 iconCx = pad + fb.Sc(26);
            Int32 iconCy = ry + (rowH / 2);
            fb.CircleOutline(iconCx, iconCy, fb.Sc(16), fb.Sc(1.4f), playing ? th.Accent : th.Ink2);
            fb.DrawGlyphCentered(iconCx, iconCy, playing ? LumuiDesignTokens.Glyphs.Stop : LumuiDesignTokens.Glyphs.Play, fb.Sc(11), 3, playing ? th.InkAccent : th.Ink);

            String meta = $"{FormatDuration(item.DurationSeconds)}  ·  {FormatSize(item.SizeBytes)}  ·  {item.ModifiedUtc.ToLocalTime():MMM d, HH:mm}";
            fb.DrawText(pad + fb.Sc(54), ry + fb.Sc(26), item.DisplayTitle, fb.Sc(14.5f), selected ? 1 : 0, th.Ink, fw - fb.Sc(70));
            fb.DrawText(pad + fb.Sc(54), ry + fb.Sc(46), meta, fb.Sc(11), 0, th.Ink2, fw - fb.Sc(70));

            Int32 ht = Math.Max(clipTop, ry);
            Int32 hb = Math.Min(bottomY, ry + rowH);
            if (hb > ht) LiteUiPrimitives.AddHit(fb, hits, pad, ht, fw, hb - ht, LiteAction.RecorderSelect, i);
        }

        return drawY + (_recordings.Count * (rowH + rowGap));
    }

    private void RenderRenameSheet(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 y = LumuiChrome.DrawPageHeader(
            fb, hits, th, barH,
            "RECORDER",
            "Rename recording",
            navAction: LiteAction.RecorderRenameCancel,
            navGlyph: LumuiDesignTokens.Glyphs.Close);

        Int32 fieldY = y + fb.Sc(12);
        Int32 fieldH = fb.Sc(54);
        fb.FillRect(pad, fieldY, fw, fieldH, th.Surface);
        fb.StrokeRect(pad, fieldY, fw, fieldH, fb.Sc(_renameKeyboardOpen ? 1.6f : 1.0f), _renameKeyboardOpen ? th.Accent : th.Hairline);
        fb.DrawText(pad + fb.Sc(12), fieldY + fb.Sc(16), LumuiText.Eyebrow("FILE NAME"), fb.Sc(9.0f), 1, _renameKeyboardOpen ? th.InkAccent : th.Ink2, fw - fb.Sc(24));

        String shown = String.IsNullOrEmpty(_renameDraft)
            ? (_renameKeyboardOpen ? "|" : "Recording name")
            : (_renameKeyboardOpen ? $"{_renameDraft}|" : _renameDraft);
        fb.DrawText(pad + fb.Sc(12), fieldY + fb.Sc(40), shown, fb.Sc(15.5f), 0, String.IsNullOrEmpty(_renameDraft) && !_renameKeyboardOpen ? th.Ink2 : th.Ink, fw - fb.Sc(24));
        LiteUiPrimitives.AddHit(fb, hits, pad, fieldY, fw, fieldH, LiteAction.RecorderRenameFocus);

        fb.DrawText(pad, fieldY + fieldH + fb.Sc(18), "Saved as .wav in /data/lumos/Recordings", fb.Sc(11.5f), 0, th.Ink2, fw);

        if (_renameKeyboardOpen)
        {
            Int32 kbH = LiteUiPrimitives.KeyboardHeight(fb, showSuggestions: false);
            LiteUiPrimitives.DrawWp75Keyboard(fb, hits, th, fb.Height - navH - kbH, _rt.Display.KeyboardLayer, LiteUiPrimitives.LangNames[_rt.Display.LanguageIndex], suggestions: null, kbState: _rt.Display.KeyboardInteraction);
        }
        else
        {
            LumuiAppBarSpec spec = new(
                Actions:
                [
                    new LumuiAppBarActionSpec("commit", LumuiDesignTokens.Glyphs.Check, "Save", Enabled: !String.IsNullOrWhiteSpace(_renameDraft)),
                    new LumuiAppBarActionSpec("cancel", LumuiDesignTokens.Glyphs.Close, "Cancel")
                ]);

            LumuiChrome.DrawAppBarFromSpec(
                fb, hits, th, navH, spec, overflowOpen: false,
                id => id switch
                {
                    "commit" => (LiteAction.RecorderRenameCommit, 0, null),
                    "cancel" => (LiteAction.RecorderRenameCancel, 0, null),
                    _ => (LiteAction.None, 0, null)
                });
        }
    }

    private void RenderRecordAppBar(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 navH)
    {
        Boolean hasAudio;
        lock (_recLock) { hasAudio = _capturedFrames > 0; }

        String modeName = _autoGainEnabled
            ? "Auto level"
            : (LumosAudioHal.ActiveProfile.HasHighSplCapsules ? "Concert" : "Raw");
        List<LumuiAppBarMenuItemSpec> menuItems =
        [
            new LumuiAppBarMenuItemSpec("discard", "Discard current recording", LumuiDesignTokens.Glyphs.Trash),
            new LumuiAppBarMenuItemSpec("gain", $"Level mode ({modeName})", LumuiDesignTokens.Glyphs.Sliders)
        ];
        if (LumosAudioHal.ActiveProfile.Microphones.Count > 1)
        {
            menuItems.Add(new LumuiAppBarMenuItemSpec("mic", $"Microphone ({ActiveMic.ShortLabel})", LumuiDesignTokens.Glyphs.Microphone));
        }

        LumuiAppBarSpec spec = new(
            Actions:
            [
                new LumuiAppBarActionSpec("rec", _isRecording && !_isPaused ? LumuiDesignTokens.Glyphs.Pause : LumuiDesignTokens.Glyphs.Microphone, _isRecording ? (_isPaused ? "Resume" : "Pause") : "Record", IsActive: _isRecording),
                new LumuiAppBarActionSpec("save", LumuiDesignTokens.Glyphs.Check, "Save", Enabled: _isRecording || hasAudio),
                new LumuiAppBarActionSpec("lib", LumuiDesignTokens.Glyphs.Bars, "Library")
            ],
            MenuItems: menuItems);

        LumuiChrome.DrawAppBarFromSpec(
            fb, hits, th, navH, spec, _overflowOpen,
            id => id switch
            {
                "rec" => (LiteAction.RecorderToggleRecord, 0, null),
                "save" => (LiteAction.RecorderStopSave, 0, null),
                "lib" => (LiteAction.RecorderTab, 1, null),
                "discard" => (LiteAction.RecorderDiscard, 0, null),
                "gain" => (LiteAction.RecorderCycleGain, -1, null),
                "mic" => (LiteAction.RecorderSelectMic, -1, null),
                _ => (LiteAction.None, 0, null)
            });
    }

    private void RenderLibraryAppBar(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 navH)
    {
        Boolean hasSel = _selectedIdx >= 0 && _selectedIdx < _recordings.Count;
        Boolean playingSel = hasSel && _player.IsPlaying && _playingPath.Equals(_recordings[_selectedIdx].FullPath, StringComparison.Ordinal);

        LumuiAppBarSpec spec = new(
            Actions:
            [
                new LumuiAppBarActionSpec("play", playingSel ? LumuiDesignTokens.Glyphs.Stop : LumuiDesignTokens.Glyphs.Play, playingSel ? "Stop" : "Play", Enabled: hasSel, IsActive: playingSel),
                new LumuiAppBarActionSpec("rename", LumuiDesignTokens.Glyphs.Pen, "Rename", Enabled: hasSel),
                new LumuiAppBarActionSpec("delete", LumuiDesignTokens.Glyphs.Trash, "Delete", Enabled: hasSel),
                new LumuiAppBarActionSpec("new", LumuiDesignTokens.Glyphs.Microphone, "New")
            ],
            MenuItems:
            [
                new LumuiAppBarMenuItemSpec("refresh", "Refresh recordings", LumuiDesignTokens.Glyphs.Refresh)
            ]);

        LumuiChrome.DrawAppBarFromSpec(
            fb, hits, th, navH, spec, _overflowOpen,
            id => id switch
            {
                "play" => (LiteAction.RecorderTogglePlay, 0, null),
                "rename" => (LiteAction.RecorderRenameStart, 0, null),
                "delete" => (LiteAction.RecorderDeleteRequest, 0, null),
                "new" => (LiteAction.RecorderTab, 0, null),
                "refresh" => (LiteAction.RecorderRefresh, 0, null),
                _ => (LiteAction.None, 0, null)
            });
    }

    private static Double ReadWavDurationSeconds(String path, Int64 fileLength)
    {
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Byte[] hdr = new Byte[44];
            if (fs.Read(hdr, 0, 44) == 44 &&
                hdr[0] == 'R' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == 'F' &&
                hdr[8] == 'W' && hdr[9] == 'A' && hdr[10] == 'V' && hdr[11] == 'E')
            {
                UInt32 byteRate = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28, 4));
                UInt32 dataSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(40, 4));
                if (byteRate > 0)
                {
                    return (Double)dataSize / byteRate;
                }
            }
        }
        catch
        {
            // Fallback to file size estimate below.
        }

        return Math.Max(0.0, (fileLength - 44.0) / (SampleRate * 2.0));
    }

    private static String FormatTimerTenths(Double seconds)
    {
        Double clamped = Math.Max(0.0, seconds);
        Int32 totalTenths = (Int32)Math.Floor(clamped * 10.0);
        Int32 mins = totalTenths / 600;
        Int32 secs = (totalTenths / 10) % 60;
        Int32 tenths = totalTenths % 10;
        return $"{mins:00}:{secs:00}.{tenths:0}";
    }

    private static String FormatDuration(Double seconds)
    {
        Int32 total = Math.Max(0, (Int32)Math.Round(seconds));
        Int32 mins = total / 60;
        Int32 secs = total % 60;
        return $"{mins:00}:{secs:00}";
    }

    private static String FormatSize(Int64 bytes)
    {
        if (bytes >= 1048576) return $"{bytes / 1048576.0:F1} MB";
        return $"{Math.Max(1, bytes / 1024)} KB";
    }

    private static String SanitizeFileStem(String raw)
    {
        StringBuilder sb = new();
        String trimmed = raw.Trim();
        for (Int32 i = 0; i < trimmed.Length; i++)
        {
            Char c = trimmed[i];
            if (Char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        StopCaptureThread();
        _player.Dispose();
    }
}
