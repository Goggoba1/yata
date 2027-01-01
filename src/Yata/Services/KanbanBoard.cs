using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Yata.Services;

public enum KanbanStatus { Doing, Planned, Later, Done }

/// <summary>A "- [ ]" line, with the indented lines under it.</summary>
public sealed class KanbanTask
{
    internal string Indent = "";
    internal string Bullet = "-";
    internal List<string> Details { get; } = new();

    /// <summary>Everything after the checkbox, tags included.</summary>
    public string Text { get; set; } = "";
    public bool Checked { get; internal set; }

    /// <summary>"BUG", "FEAT" and "ART", from "[BUG]" and the like.</summary>
    public IReadOnlyList<string> Tags =>
        Regex.Matches(Text, @"\[(BUG|FEAT|ART)\]", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.ToUpperInvariant()).Distinct().ToList();

    /// <summary>A "!" on its own, as in "! fix the crash".</summary>
    public bool Urgent => Regex.IsMatch(Text, @"(^|\s|\])!(\s|\[|$)");
}

/// <summary>
/// A TODO.md with "## Doing", "## Planned", "## Later" and "## Done" sections. Whatever else the
/// file holds (notes, other headings, code blocks) is written back as it was.
/// </summary>
public sealed class KanbanBoard
{
    private sealed class Section
    {
        public string? Heading;
        public KanbanStatus? Status;
        public List<object> Lines { get; } = new(); // string or KanbanTask
    }

    private static readonly Regex TaskLine = new(@"^([ \t]*)([-*+]) \[([ xX])\] ?(.*)$");
    private static readonly Regex HeadingLine = new(@"^##[ \t]+(.*?)[ \t#]*$");

    private readonly List<Section> _sections = new() { new Section() };
    private string _newline = "\n";
    private bool _finalNewline = true;

    public static KanbanBoard Parse(string markdown)
    {
        var board = new KanbanBoard();
        if (markdown.Length == 0)
            return board;

        board._newline = markdown.Contains("\r\n") ? "\r\n" : "\n";
        board._finalNewline = markdown.EndsWith('\n');
        var lines = markdown.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        if (board._finalNewline)
            lines.RemoveAt(lines.Count - 1);

        var section = board._sections[0];
        KanbanTask? task = null;
        bool fenced = false;
        foreach (var line in lines)
        {
            if (task != null && line.Length > task.Indent.Length && line.StartsWith(task.Indent, StringComparison.Ordinal) &&
                line[task.Indent.Length] is ' ' or '\t' && !string.IsNullOrWhiteSpace(line))
            {
                task.Details.Add(line);
                continue;
            }
            task = null;

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                fenced = !fenced;
            else if (!fenced && HeadingLine.Match(line) is { Success: true } heading)
            {
                section = new Section { Heading = line, Status = StatusOf(heading.Groups[1].Value) };
                board._sections.Add(section);
                continue;
            }
            else if (!fenced && section.Status != null && TaskLine.Match(line) is { Success: true } match)
            {
                task = new KanbanTask
                {
                    Indent = match.Groups[1].Value,
                    Bullet = match.Groups[2].Value,
                    Checked = match.Groups[3].Value != " ",
                    Text = match.Groups[4].Value,
                };
                section.Lines.Add(task);
                continue;
            }
            section.Lines.Add(line);
        }
        return board;
    }

    private static KanbanStatus? StatusOf(string name) => name.ToLowerInvariant() switch
    {
        "doing" => KanbanStatus.Doing,
        "planned" => KanbanStatus.Planned,
        "later" => KanbanStatus.Later,
        "done" => KanbanStatus.Done,
        _ => null,
    };

    /// <summary>The tasks of a column. A task ticked in another section counts as Done.</summary>
    public IReadOnlyList<KanbanTask> Tasks(KanbanStatus status) =>
        _sections.Where(s => s.Status != null)
            .SelectMany(s => s.Lines.OfType<KanbanTask>().Where(t => (t.Checked ? KanbanStatus.Done : s.Status) == status))
            .ToList();

    public KanbanTask Add(KanbanStatus status, string text)
    {
        var task = new KanbanTask { Text = text.ReplaceLineEndings(" ").Trim(), Checked = status == KanbanStatus.Done };
        Append(status, task);
        return task;
    }

    public void Move(KanbanTask task, KanbanStatus status)
    {
        var from = _sections.FirstOrDefault(s => s.Lines.Contains(task));
        if (from == null)
            return;
        bool done = status == KanbanStatus.Done;
        if (from.Status == status && task.Checked == done)
            return;
        from.Lines.Remove(task);
        task.Checked = done;
        Append(status, task);
    }

    /// <summary>Later to Planned, Planned to Doing.</summary>
    public void Promote(KanbanTask task)
    {
        if (Tasks(KanbanStatus.Later).Contains(task))
            Move(task, KanbanStatus.Planned);
        else if (Tasks(KanbanStatus.Planned).Contains(task))
            Move(task, KanbanStatus.Doing);
    }

    private void Append(KanbanStatus status, KanbanTask task)
    {
        var section = _sections.FirstOrDefault(s => s.Status == status);
        if (section == null)
        {
            var last = _sections[^1];
            bool empty = last.Heading == null && last.Lines.Count == 0;
            if (!empty && last.Lines.LastOrDefault() is not "")
                last.Lines.Add("");
            section = new Section { Heading = "## " + status, Status = status };
            _sections.Add(section);
        }
        // Before the blank lines that separate this section from the next.
        int index = section.Lines.Count;
        while (index > 0 && section.Lines[index - 1] is string blank && string.IsNullOrWhiteSpace(blank))
            index--;
        section.Lines.Insert(index, task);
    }

    public string ToMarkdown()
    {
        var lines = new List<string>();
        foreach (var section in _sections)
        {
            if (section.Heading != null)
                lines.Add(section.Heading);
            foreach (var line in section.Lines)
            {
                if (line is KanbanTask task)
                {
                    lines.Add($"{task.Indent}{task.Bullet} [{(task.Checked ? 'x' : ' ')}] {task.Text}");
                    lines.AddRange(task.Details);
                }
                else
                {
                    lines.Add((string)line);
                }
            }
        }
        var result = new StringBuilder(string.Join(_newline, lines));
        if (_finalNewline && lines.Count > 0)
            result.Append(_newline);
        return result.ToString();
    }
}
