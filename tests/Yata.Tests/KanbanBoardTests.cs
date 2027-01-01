using Yata.Services;

namespace Yata.Tests;

/// <summary>TODO.md in, board, TODO.md out.</summary>
public class KanbanBoardTests
{
    private const string Sample =
        "# Game\n\nNotes stay.\n\n## Doing\n- [ ] [BUG] ! Fix jump\n  falls through floors\n\n" +
        "## Planned\n- [ ] [ART] Raven idle\n\n## Later\n* [ ] Gamepad\n\n## Done\n- [x] Title screen\n\n" +
        "## Ideas\n- [ ] not a task here\n```\n## Doing\n- [ ] sample\n```\n";

    [Theory]
    [InlineData(Sample)]
    [InlineData("## Doing\r\n- [ ] a\r\n")]
    [InlineData("no sections")]
    [InlineData("")]
    public void An_unchanged_board_is_written_back_identically(string markdown) =>
        Assert.Equal(markdown, KanbanBoard.Parse(markdown).ToMarkdown());

    [Fact]
    public void Reads_columns_tags_and_urgency()
    {
        var board = KanbanBoard.Parse(Sample);

        var doing = Assert.Single(board.Tasks(KanbanStatus.Doing));
        Assert.Equal(new[] { "BUG" }, doing.Tags);
        Assert.True(doing.Urgent);
        Assert.Single(board.Tasks(KanbanStatus.Planned));
        Assert.Single(board.Tasks(KanbanStatus.Later));
        Assert.Single(board.Tasks(KanbanStatus.Done));
    }

    [Fact]
    public void Moving_to_done_ticks_and_takes_the_details_along()
    {
        var board = KanbanBoard.Parse(Sample);
        board.Move(board.Tasks(KanbanStatus.Doing)[0], KanbanStatus.Done);

        Assert.Contains("- [x] Title screen\n- [x] [BUG] ! Fix jump\n  falls through floors\n\n## Ideas",
            board.ToMarkdown());
        Assert.Empty(board.Tasks(KanbanStatus.Doing));
    }

    [Fact]
    public void Promoting_goes_later_planned_doing()
    {
        var board = KanbanBoard.Parse(Sample);
        var task = board.Tasks(KanbanStatus.Later)[0];

        board.Promote(task);
        Assert.Contains(task, board.Tasks(KanbanStatus.Planned));
        board.Promote(task);
        Assert.Contains(task, board.Tasks(KanbanStatus.Doing));
    }

    [Fact]
    public void A_ticked_task_counts_as_done_wherever_it_is()
    {
        var board = KanbanBoard.Parse("## Doing\n- [x] shipped\n");

        Assert.Single(board.Tasks(KanbanStatus.Done));
        Assert.Empty(board.Tasks(KanbanStatus.Doing));
    }

    [Fact]
    public void Missing_sections_are_created()
    {
        var board = KanbanBoard.Parse("");
        board.Add(KanbanStatus.Doing, "first");
        board.Add(KanbanStatus.Later, "second");

        Assert.Equal("## Doing\n- [ ] first\n\n## Later\n- [ ] second\n", board.ToMarkdown());
    }
}
