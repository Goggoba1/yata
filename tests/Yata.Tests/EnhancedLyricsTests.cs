using System.IO;
using Yata.Services;

namespace Yata.Tests;

/// <summary>Word-by-word (enhanced) LRC.</summary>
public class EnhancedLyricsTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Word_stamps_become_words_and_leave_the_text_clean()
    {
        var line = Lyrics.Parse("[00:10.00] <00:10.00> Hello <00:10.50> big <00:11.00> world <00:12.00>")!.Lines[0];

        Assert.Equal("Hello big world", line.Text);
        Assert.Equal(new[] { "Hello ", "big ", "world " }, line.Words!.Select(w => w.Text));
        Assert.Equal(new[] { S(10), S(10.5), S(11) }, line.Words!.Select(w => w.Time));
    }

    [Fact]
    public void Text_before_the_first_word_stamp_starts_with_the_line()
    {
        var line = Lyrics.Parse("[00:05.00]One <00:06.00>two")!.Lines[0];

        Assert.Equal(new[] { S(5), S(6) }, line.Words!.Select(w => w.Time));
    }

    [Theory]
    [InlineData(9.9, 0)]
    [InlineData(10, 1)]
    [InlineData(10.5, 2)]
    [InlineData(30, 2)]
    public void Counts_the_words_already_sung(double position, int sung)
    {
        var line = Lyrics.Parse("[00:10.00]<00:10.00>a <00:10.50>b")!.Lines[0];

        Assert.Equal(sung, line.WordsSungAt(S(position)));
    }

    [Fact]
    public void A_repeated_line_shifts_its_words()
    {
        var lyrics = Lyrics.Parse("[00:10.00][00:40.00]<00:10.00>la <00:11.00>la")!;

        Assert.Equal(new[] { S(40), S(41) }, lyrics.Lines[1].Words!.Select(w => w.Time));
    }

    [Fact]
    public void A_plain_line_has_no_words()
    {
        Assert.Null(Lyrics.Parse("[00:01.00]Just a line")!.Lines[0].Words);
        Assert.Equal("", Lyrics.Parse("[00:01.00]<00:01.00>")!.Lines[0].Text);
    }

    [Fact]
    public void The_next_change_is_the_next_word_or_line()
    {
        var lyrics = Lyrics.Parse("[00:10.00]<00:10.00>a <00:12.00>b\n[00:20.00]c")!;

        Assert.Equal(S(1), lyrics.UntilNextChange(S(11)));
        Assert.Equal(S(7), lyrics.UntilNextChange(S(13)));
        Assert.Null(lyrics.UntilNextChange(S(21)));
    }
}
