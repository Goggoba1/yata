using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Yata.Helpers;

namespace Yata.Services;

public sealed record MediaState(
    string Title,
    string Artist,
    string SourceApp,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset PositionUpdatedAt,
    double PlaybackRate,
    BitmapImage? Thumbnail)
{
    /// <summary>False when the player says its position can't be changed.</summary>
    public bool CanSeek { get; init; } = true;

    /// <summary>Position extrapolated from the last timeline update while playing.</summary>
    public TimeSpan CurrentPosition
    {
        get
        {
            var position = Position;
            if (IsPlaying)
                position += TimeSpan.FromTicks((long)((DateTimeOffset.Now - PositionUpdatedAt).Ticks * PlaybackRate));

            if (position < TimeSpan.Zero)
                return TimeSpan.Zero;
            return Duration > TimeSpan.Zero && position > Duration ? Duration : position;
        }
    }
}

/// <summary>One media session as seen by <see cref="MediaService.Pick"/>.</summary>
/// <param name="IsUntitled">Seen with no title: a game's or a notification's sound, a clip on a page.</param>
internal readonly record struct SessionCandidate(bool IsPlaying, bool IsShown, bool IsSystemCurrent, bool IsUntitled = false);

/// <summary>
/// Follows a Windows media session (SMTC), which covers Spotify, browsers and most players:
/// the one actually playing, rather than whatever Windows last called "current".
/// All events and state changes are delivered on the UI dispatcher.
/// </summary>
public sealed class MediaService
{
    private readonly Dispatcher _dispatcher;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> _onMediaProperties;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _onPlaybackInfo;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> _onTimeline;
    // Watches every session's play/pause, so a player that starts in the background can take over.
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _onAnyPlayback;

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private IReadOnlyList<GlobalSystemMediaTransportControlsSession> _watched = Array.Empty<GlobalSystemMediaTransportControlsSession>();
    private int _propertiesVersion;
    // Players (by app id) last seen with no title: picked only when there's nothing else.
    private readonly HashSet<string> _untitled = new();

    private string _title = "";
    private string _artist = "";
    private BitmapImage? _thumbnail;
    private bool _isPlaying;
    private bool _canSeek = true;
    private readonly PlaybackClock _clock = new();
    // Where the player's timeline starts; seeking is in its terms.
    private TimeSpan _start;
    // A play/pause just clicked: ignore contrary reports until the player has had time to react.
    private (bool Playing, DateTime Until)? _expected;
    private static readonly TimeSpan OptimisticFor = TimeSpan.FromSeconds(3);

    public MediaState? Current { get; private set; }

    public event Action? Changed;

    public MediaService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _onMediaProperties = (_, _) => _dispatcher.Post("media", () => _ = ReadMediaPropertiesAsync());
        _onPlaybackInfo = (_, _) => _dispatcher.Post("media", () => { ReadPlaybackInfo(); Publish(); });
        _onTimeline = (_, _) => _dispatcher.Post("media", () => { ReadTimeline(); Publish(); });
        _onAnyPlayback = (s, _) => _dispatcher.Post("media", () => OnAnyPlayback(s));
    }

    public async Task InitializeAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += (_, _) => _dispatcher.Post("media", AttachBestSession);
        _manager.SessionsChanged += (_, _) => _dispatcher.Post("media", () =>
        {
            WatchSessions();
            AttachBestSession();
            SourcesChanged?.Invoke();
        });
        WatchSessions();
        AttachBestSession();
    }

    /// <summary>
    /// Which session to show: keep the shown one while it plays; otherwise prefer Windows'
    /// current session if it plays, then any session that plays; with nothing playing, stay
    /// on the paused one already shown, then fall back to Windows' current one. -1 for none.
    /// Untitled sessions count only when there's nothing else: a sound with nothing to show mustn't
    /// hide a real player that's merely paused.
    /// </summary>
    internal static int Pick(IReadOnlyList<SessionCandidate> sessions)
    {
        bool anyTitled = sessions.Any(s => !s.IsUntitled);

        int Find(Func<SessionCandidate, bool> match)
        {
            for (int i = 0; i < sessions.Count; i++)
                if ((!anyTitled || !sessions[i].IsUntitled) && match(sessions[i]))
                    return i;
            return -1;
        }

        foreach (var rule in new Func<SessionCandidate, bool>[]
                 {
                     s => s.IsShown && s.IsPlaying,
                     s => s.IsSystemCurrent && s.IsPlaying,
                     s => s.IsPlaying,
                     s => s.IsShown,
                     s => s.IsSystemCurrent,
                     _ => true,
                 })
        {
            int index = Find(rule);
            if (index >= 0)
                return index;
        }
        return -1;
    }

    private void WatchSessions()
    {
        foreach (var session in _watched)
            session.PlaybackInfoChanged -= _onAnyPlayback;
        try
        {
            _watched = _manager?.GetSessions().ToList() ?? new List<GlobalSystemMediaTransportControlsSession>();
        }
        catch (Exception ex)
        {
            Log.Warn("media", "Falha ao listar as sessões de mídia", ex);
            _watched = Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }
        foreach (var session in _watched)
            session.PlaybackInfoChanged += _onAnyPlayback;
    }

    private void AttachBestSession()
    {
        // Forget untitled players, and choices about players, that closed.
        var open = _watched.Select(AppIdOf).OfType<string>().ToHashSet();
        _untitled.RemoveWhere(id => !open.Contains(id));
        _choice.Keep(open);

        var players = new List<(GlobalSystemMediaTransportControlsSession Session, string? Id, bool Playing)>();
        bool choiceChanged = false;
        foreach (var session in _watched)
        {
            string? id = AppIdOf(session);
            bool playing = IsPlaying(session);
            if (id != null)
                choiceChanged |= _choice.Seen(id, playing);
            // Taken off the notch with ✕: not a candidate until it starts playing again.
            if (id == null || !_choice.IsRemoved(id))
                players.Add((session, id, playing));
        }

        var chosen = players.FirstOrDefault(p => p.Id != null && p.Id == _choice.Chosen).Session;
        if (chosen != null)
        {
            Attach(chosen);
        }
        else
        {
            var current = _manager?.GetCurrentSession();
            if (current != null && AppIdOf(current) is { } currentId && _choice.IsRemoved(currentId))
                current = null;
            var candidates = players.Select(p => new SessionCandidate(
                p.Playing,
                _session != null && SameSession(p.Session, _session),
                current != null && SameSession(p.Session, current),
                p.Id != null && _untitled.Contains(p.Id))).ToList();
            int index = Pick(candidates);
            Attach(index >= 0 ? players[index].Session : current);
        }
        if (choiceChanged)
            SourcesChanged?.Invoke();
    }

    // ---- Switching (⇄) and taking off (✕) players ------------------------------------

    private readonly PlayerChoice _choice = new();

    /// <summary>Players came or went, or a choice about them changed: the ⇄ and ✕ buttons follow.</summary>
    public event Action? SourcesChanged;

    // What ⇄ goes through: open players not taken off and with something to show.
    private List<GlobalSystemMediaTransportControlsSession> Switchable() =>
        _watched.Where(s => AppIdOf(s) is { } id && !_choice.IsRemoved(id) && !_untitled.Contains(id)).ToList();

    /// <summary>The app id ⇄ would switch to; null with fewer than two players.</summary>
    public string? NextSource => NextSession() is { } next ? AppIdOf(next) : null;

    private GlobalSystemMediaTransportControlsSession? NextSession()
    {
        var players = Switchable();
        if (players.Count < 2)
            return null;
        int index = _session == null ? -1 : players.FindIndex(s => SameSession(s, _session));
        return players[(index + 1) % players.Count];
    }

    /// <summary>Shows and controls the next player (Spotify ⇄ a YouTube tab), until another one starts playing.</summary>
    public void SwitchToNext()
    {
        if (NextSession() is not { } next || AppIdOf(next) is not { } id)
            return;
        _choice.Choose(id);
        AttachBestSession();
        SourcesChanged?.Invoke();
    }

    /// <summary>Takes the shown player off the notch (the app keeps running) until it starts playing again.</summary>
    public void RemoveCurrent()
    {
        if (_session is not { } session || AppIdOf(session) is not { } id)
            return;
        _choice.Seen(id, IsPlaying(session)); // So "starts playing again" is measured from now.
        _choice.Remove(id);
        AttachBestSession();
        SourcesChanged?.Invoke();
    }

    /// <summary>
    /// Any session played or paused. An untitled one may have something to show now (a new video): its title
    /// is read without attaching it, so a sound that still has none doesn't flash an empty player.
    /// </summary>
    private void OnAnyPlayback(GlobalSystemMediaTransportControlsSession session)
    {
        if (AppIdOf(session) is { } id && _untitled.Contains(id))
            _ = RecheckTitleAsync(session, id);
        AttachBestSession();
    }

    private async Task RecheckTitleAsync(GlobalSystemMediaTransportControlsSession session, string id)
    {
        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            if (!string.IsNullOrWhiteSpace(properties?.Title) && _untitled.Remove(id))
                AttachBestSession();
        }
        catch (Exception)
        {
            // Closed meanwhile.
        }
    }

    private static string? AppIdOf(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.SourceAppUserModelId;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception)
        {
            return false; // Closed between the listing and the read.
        }
    }

    // WinRT may hand out a new wrapper for the same session; the app id is what identifies it.
    private static bool SameSession(GlobalSystemMediaTransportControlsSession a, GlobalSystemMediaTransportControlsSession b)
    {
        try
        {
            return ReferenceEquals(a, b) || a.SourceAppUserModelId == b.SourceAppUserModelId;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Flips the button and the local clock at once; remote players answer late.</summary>
    public async Task TogglePlayPauseAsync()
    {
        var session = _session;
        if (session == null)
            return;
        bool playing = !_isPlaying;
        _expected = (playing, DateTime.UtcNow + OptimisticFor);
        _isPlaying = playing;
        _clock.SetPlaying(playing);
        Publish();

        bool accepted = false;
        try
        {
            accepted = await session.TryTogglePlayPauseAsync();
        }
        catch (Exception)
        {
            // The player may have closed in the meantime.
        }
        if (accepted)
            await Task.Delay(OptimisticFor);
        if (_session == null)
            return;
        // Refused, or the time is up: show whatever the player really says.
        if (!accepted || _expected is { Until: var until } && DateTime.UtcNow >= until.AddMilliseconds(-100))
        {
            _expected = null;
            ReadPlaybackInfo();
            Publish();
        }
    }

    public Task NextAsync() => Run(s => s.TrySkipNextAsync());

    public Task PreviousAsync() => Run(s => s.TrySkipPreviousAsync());

    public Task SeekAsync(TimeSpan position)
    {
        if (!_canSeek)
            return Task.CompletedTask;
        // Optimistic update so the progress bar doesn't jump back while the player catches up.
        _clock.Seek(position);
        position = _clock.Position;
        Publish();
        return Run(s => s.TryChangePlaybackPositionAsync((_start + position).Ticks));
    }

    private async Task Run(Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> action)
    {
        var session = _session;
        if (session == null)
            return;
        try
        {
            await action(session);
        }
        catch (Exception)
        {
            // The player may have closed in the meantime; nothing useful to report.
        }
    }

    private void Attach(GlobalSystemMediaTransportControlsSession? next)
    {
        if (_session != null && next != null && SameSession(_session, next))
            return;

        if (_session != null)
        {
            _session.MediaPropertiesChanged -= _onMediaProperties;
            _session.PlaybackInfoChanged -= _onPlaybackInfo;
            _session.TimelinePropertiesChanged -= _onTimeline;
        }

        _session = next;
        _propertiesVersion++;
        _title = _artist = "";
        _thumbnail = null;
        _clock.Reset();
        _start = TimeSpan.Zero;
        _expected = null;
        _isPlaying = false;
        _canSeek = true;

        if (_session == null)
        {
            Publish();
            return;
        }

        _session.MediaPropertiesChanged += _onMediaProperties;
        _session.PlaybackInfoChanged += _onPlaybackInfo;
        _session.TimelinePropertiesChanged += _onTimeline;

        ReadPlaybackInfo();
        ReadTimeline();
        _ = ReadMediaPropertiesAsync();
    }

    private async Task ReadMediaPropertiesAsync()
    {
        var session = _session;
        if (session == null)
            return;

        int version = ++_propertiesVersion;
        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            if (version != _propertiesVersion || properties == null)
                return;

            var thumbnail = properties.Thumbnail != null ? await LoadThumbnailAsync(properties.Thumbnail) : null;
            if (version != _propertiesVersion)
                return;

            string title = properties.Title ?? "";
            string artist = properties.Artist ?? "";
            if (_title.Length > 0 && (title != _title || artist != _artist))
            {
                _clock.NewTrack();
                ReadTimeline();
            }
            _title = title;
            _artist = artist;
            _thumbnail = thumbnail;
            Publish();

            // A session with nothing to show: note it, and pick again in case a titled player is waiting.
            if (AppIdOf(session) is { } id)
            {
                if (string.IsNullOrWhiteSpace(_title))
                {
                    if (_untitled.Add(id))
                        AttachBestSession();
                }
                else
                {
                    _untitled.Remove(id);
                }
            }
        }
        catch (Exception)
        {
            // Sessions can disappear between the event and the read.
        }
    }

    private void ReadPlaybackInfo()
    {
        if (_session == null)
            return;

        GlobalSystemMediaTransportControlsSessionPlaybackInfo info;
        try
        {
            info = _session.GetPlaybackInfo();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return; // The player closed this session meanwhile; SessionsChanged brings the next one.
        }
        if (info == null)
            return; // Same, caught a moment later: Windows answers with nothing instead of an error.
        bool isPlaying = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        _canSeek = info.Controls.IsPlaybackPositionEnabled;
        _clock.Rate = info.PlaybackRate ?? 1.0;
        if (_expected is { } expected)
        {
            if (isPlaying != expected.Playing && DateTime.UtcNow < expected.Until)
                return;
            _expected = null;
        }

        _isPlaying = isPlaying;
        _clock.SetPlaying(isPlaying); // Also freezes the position: many players send no timeline on pause.
    }

    private void ReadTimeline()
    {
        if (_session == null)
            return;

        GlobalSystemMediaTransportControlsSessionTimelineProperties timeline;
        try
        {
            timeline = _session.GetTimelineProperties();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return; // Same: a session that just closed.
        }
        _start = timeline.StartTime;
        var duration = timeline.EndTime - timeline.StartTime;
        _clock.Duration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
        _clock.Report(timeline.Position - timeline.StartTime, timeline.LastUpdatedTime, DateTimeOffset.Now);
    }

    /// <summary>
    /// Shows a made-up track, playing from the start, instead of following Windows' sessions.
    /// Only for measurements (--bench): the controls do nothing without a session.
    /// </summary>
    internal void Simulate(string title, string artist, TimeSpan duration, TimeSpan position = default, BitmapImage? cover = null)
    {
        _title = title;
        _artist = artist;
        _isPlaying = true;
        _clock.Reset();
        _clock.Duration = duration;
        _clock.SetPlaying(true);
        _clock.Seek(position);
        _thumbnail = cover;
        Current = Snapshot();
        Changed?.Invoke();
    }

    private MediaState Snapshot() => new(
        _title, _artist, _session?.SourceAppUserModelId ?? "", _isPlaying,
        _clock.Position, _clock.Duration, DateTimeOffset.Now, _clock.Rate, _thumbnail) { CanSeek = _canSeek };

    private void Publish()
    {
        Current = _session == null || string.IsNullOrWhiteSpace(_title) ? null : Snapshot();
        Changed?.Invoke();
    }

    private static async Task<BitmapImage?> LoadThumbnailAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            using var stream = await reference.OpenReadAsync();
            using var input = stream.AsStreamForRead();
            var buffer = new MemoryStream();
            await input.CopyToAsync(buffer);
            buffer.Position = 0;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 240;
            image.StreamSource = buffer;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
