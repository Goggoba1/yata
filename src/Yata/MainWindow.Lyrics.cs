using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Yata.Helpers;
using Yata.Interop;
using Yata.Services;
using Yata.Views;
using Glyphs = Yata.Services.Glyphs;
using MediaState = Yata.Services.MediaState;

namespace Yata;

// Synced lyrics: list, highlight, scrolling.
public partial class MainWindow
{
    // Highlight a line slightly early so it doesn't feel late against the audio.
    private static readonly TimeSpan LyricLead = TimeSpan.FromMilliseconds(200);
    private const double LyricZoom = 1.04;
    private static readonly TimeSpan LyricMinWait = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan LyricResync = TimeSpan.FromSeconds(5);

    private readonly LyricsService _lyricsService = new();
    private string? _lyricsTrack;
    private CancellationTokenSource? _lyricsCts;
    private int _lyricIndex = -1;
    private int _wordsSung = -1;
    private static readonly TimeSpan OffsetStep = TimeSpan.FromMilliseconds(500);
    private TimeSpan _lyricsOffset;

    // Where in the lyrics the song is: the player's position, the lead and the user's correction.
    private TimeSpan LyricPosition => _state!.CurrentPosition + LyricLead + _lyricsOffset;

    private async void LoadLyrics(MediaState? media)
    {
        _lyricsCts?.Cancel();
        SetLyrics(null);
        if (media == null || !Settings.LyricsEnabled)
            return;

        var cts = _lyricsCts = new CancellationTokenSource();
        try
        {
            // Players send the new title before the new duration; wait for the timeline to settle
            // so the duration match doesn't use the previous track's length.
            await Task.Delay(700, cts.Token);
            var lyrics = await _lyricsService.FindAsync(_state ?? media, cts.Token);
            if (!cts.IsCancellationRequested)
                SetLyrics(lyrics);
        }
        catch (Exception ex)
        {
            // Cancelled by a track change, or lyrics unavailable; the player works without them.
            if (ex is not OperationCanceledException)
                Log.Warn("lyrics", "Falha ao carregar a letra", ex);
        }
    }

    private void SetLyrics(Lyrics? lyrics)
    {
        _lyrics = lyrics;
        _lyricIndex = -1;
        _wordsSung = -1;
        _lyricsOffset = lyrics != null && _state != null ? _lyricsService.OffsetFor(_state) : TimeSpan.Zero;
        LyricsLines.Children.Clear();
        LyricsScroll.BeginAnimation(TranslateTransform.YProperty, null);
        LyricsScroll.Y = 0;

        if (lyrics != null)
        {
            for (int i = 0; i < lyrics.Lines.Count; i++)
            {
                var text = lyrics.Lines[i].Text;
                var line = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(text) ? "♪" : text,
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    // Right margin leaves room for the current line's slight zoom.
                    Margin = new Thickness(0, 4, 14, 4),
                    // Its own brush (not the shared resource): each line's color is animated.
                    Foreground = new SolidColorBrush(PaletteColor("LyricDimBrush")),
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = new ScaleTransform(),
                    Cursor = Cursors.Hand,
                    Tag = i,
                };
                line.MouseLeftButtonUp += OnLyricClick;
                LyricsLines.Children.Add(line);
            }
        }

        UpdateTargets();
        UpdateLyricsTimer();
        UpdateLyricLine();
        UpdateCompactText();
    }

    /// <summary>
    /// Wakes up when the next line is due rather than polling the position. Media changes
    /// (seek, pause, new track) call this again, and long lines are re-checked every few seconds
    /// because some players (browsers) report their position late.
    /// </summary>
    private void UpdateLyricsTimer()
    {
        _lyricsTimer.Stop();
        if (_lyrics == null || _state?.IsPlaying != true || !IsVisible)
            return;
        if (_lyrics.UntilNextChange(LyricPosition) is not { } until)
            return; // Past the last line; a seek back comes in as a media change.

        var wait = TimeSpan.FromTicks((long)(until.Ticks / Math.Max(_state.PlaybackRate, 0.1)));
        _lyricsTimer.Interval = wait < LyricMinWait ? LyricMinWait : wait > LyricResync ? LyricResync : wait;
        _lyricsTimer.Start();
    }

    private void UpdateLyricLine()
    {
        if (_lyrics == null || _state == null)
            return;

        int index = _lyrics.IndexAt(LyricPosition);
        if (index == _lyricIndex)
        {
            HighlightWords();
            return;
        }

        if (_lyricIndex >= 0 && _lyricIndex < LyricsLines.Children.Count)
        {
            var previous = (TextBlock)LyricsLines.Children[_lyricIndex];
            if (_lyrics.Lines[_lyricIndex].Words != null)
                previous.Text = _lyrics.Lines[_lyricIndex].Text; // Back to one color.
            HighlightLyric(previous, false);
        }
        if (index >= 0)
            HighlightLyric((TextBlock)LyricsLines.Children[index], true);

        _lyricIndex = index;
        _wordsSung = -1;
        HighlightWords();
        ScrollLyrics(animate: true);
        UpdateCompactText();
    }

    /// <summary>With word timings, the words still to come stay dim. Without them the whole line is lit.</summary>
    private void HighlightWords()
    {
        if (_lyrics == null || _lyricIndex < 0 || _lyrics.Lines[_lyricIndex] is not { Words: { } words } current)
            return;
        int sung = current.WordsSungAt(LyricPosition);
        if (sung == _wordsSung)
            return;
        _wordsSung = sung;

        var line = (TextBlock)LyricsLines.Children[_lyricIndex];
        line.Inlines.Clear();
        for (int i = 0; i < words.Count; i++)
        {
            var run = new Run(words[i].Text);
            if (i >= sung)
                run.SetResourceReference(TextElement.ForegroundProperty, "LyricDimBrush");
            line.Inlines.Add(run);
        }
    }

    private void OnLyricsSooner(object sender, RoutedEventArgs e) => NudgeLyrics(OffsetStep);

    private void OnLyricsLater(object sender, RoutedEventArgs e) => NudgeLyrics(-OffsetStep);

    private void NudgeLyrics(TimeSpan step)
    {
        if (_lyrics == null || _state == null)
            return;
        _lyricsOffset += step;
        _lyricsService.SaveOffset(_state, _lyricsOffset);
        UpdateLyricLine();
        UpdateLyricsTimer();
    }

    /// <summary>The current line brightens and grows a little; eased only while the lyrics are on screen.</summary>
    private void HighlightLyric(TextBlock line, bool current)
    {
        var brush = (SolidColorBrush)line.Foreground;
        var scale = (ScaleTransform)line.RenderTransform;
        Color color = PaletteColor(current ? "TextPrimary" : "LyricDimBrush");
        double size = current ? LyricZoom : 1;

        if (ExpandedView.Visibility != Visibility.Visible || Motion.Reduced)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            brush.Color = color;
            scale.ScaleX = scale.ScaleY = size;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(320);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(size, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(size, duration) { EasingFunction = ease });
    }

    private Color PaletteColor(string key) => ((SolidColorBrush)FindResource(key)).Color;

    private void ScrollLyrics(bool animate)
    {
        if (LyricsLines.Children.Count == 0 || LyricsPanel.ActualHeight <= 0)
            return;

        var line = (FrameworkElement)LyricsLines.Children[Math.Max(_lyricIndex, 0)];
        if (line.ActualHeight <= 0)
            return;

        double center = line.TranslatePoint(new Point(0, 0), LyricsLines).Y + line.ActualHeight / 2;
        double target = LyricsPanel.ActualHeight / 2 - center;

        if (animate && !Motion.Reduced)
        {
            LyricsScroll.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(450))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
        else
        {
            LyricsScroll.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsScroll.Y = target;
        }
    }

    private void OnLyricsLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        LyricsFade.EndPoint = new Point(0, LyricsPanel.ActualHeight);
        ScrollLyrics(animate: false);
    }

    private void OnLyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_lyrics == null || sender is not TextBlock { Tag: int index })
            return;

        _ = _media.SeekAsync(_lyrics.Lines[index].Time - _lyricsOffset);
        e.Handled = true;
    }
}
