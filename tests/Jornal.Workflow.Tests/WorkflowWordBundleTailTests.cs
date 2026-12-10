using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowWordBundleTailTests
{
    [Theory]
    [InlineData(true, "\r", 100, 0, 0, 98)]
    [InlineData(false, "note\r", 100, 0, 0, 98)]
    [InlineData(false, "\f\r", 100, 0, 0, 98)]
    [InlineData(false, "\r", 99, 0, 0, 98)]
    [InlineData(false, "\r", 100, 1, 0, 98)]
    [InlineData(false, "\r", 100, 0, 1, 98)]
    [InlineData(false, "\r", 100, 0, 0, 99)]
    public void CompactsOnlyAnEmptyUnanchoredFinalParagraph(bool expected, string text, int end, int fields, int bookmarks, int anchor)
    {
        var format = new Format();
        var tail = new Tail(99, end, text, new(fields), new(bookmarks), format);
        var document = new Document(new(100, new(new(tail))), new(new(new(anchor))));
#pragma warning disable CA1416 // Only the Word object-model contract is exercised here, with no COM calls.
        Assert.Equal(expected, WorkflowWordMap.TryCompactBundleTail(document, value => value));
#pragma warning restore CA1416
        Assert.Equal(text, tail.Text);
        Assert.Equal(expected ? 4 : 0, format.LineSpacingRule);
        Assert.Equal(expected ? 1f : 12f, format.LineSpacing);
        Assert.Equal(expected ? 0f : 6f, format.SpaceBefore);
        Assert.Equal(expected ? 0f : 6f, format.SpaceAfter);
        Assert.Equal(expected ? 0 : -1, format.SpaceBeforeAuto);
        Assert.Equal(expected ? 0 : -1, format.SpaceAfterAuto);
    }

    [Theory]
    [InlineData(true, "\t\r\v\v\r", 90, 90, 89, -1, false)]
    [InlineData(false, "\t\rЧертёж проверен\r", 90, 90, 89, -1, false)]
    [InlineData(false, "\t\r\f\r", 90, 90, 89, -1, false)]
    [InlineData(false, "\t\r\v\v\r", 90, 89, 88, -1, false)]
    [InlineData(false, "\t\r\v\v\r", 90, 90, 90, -1, false)]
    [InlineData(false, "\t\r\v\v\r", 90, 90, 89, 3, false)]
    [InlineData(false, "\t\r\v\v\r", 90, 90, 89, -1, true)]
    public void SourceCleanupTouchesOnlyTheEmptyParagraphsAfterTheTable(bool expected, string text,
        int tableEnd, int paragraphStart, int anchor, int protection, bool trackRevisions)
    {
        var format = new Format();
        var tail = new Tail(paragraphStart, 100, text, new(), new(), format);
        var doc = new SourceDocument(new(100, new(new(tail))), new(new(new(anchor))),
            new(new(new(tableEnd))), tail, protection, trackRevisions);
#pragma warning disable CA1416 // Test doubles, no native Word calls.
        Assert.Equal(expected, WorkflowWordMap.TryCompactSourceBundleTail(doc, value => value));
#pragma warning restore CA1416
        Assert.Equal(text, tail.Text);
        Assert.Equal(expected ? 1f : 12f, format.LineSpacing);
    }

    public sealed record Document(Body Content, Shapes Shapes);
    public sealed record Body(int End, Paragraphs Paragraphs);
    public sealed record Paragraphs(Paragraph Last) { public Paragraph First => Last; }
    public sealed record Paragraph(Tail Range);
    public sealed record Items(int Count = 0);
    public sealed record Tail(int Start, int End, string Text, Items Fields, Items Bookmarks, Format ParagraphFormat)
    {
        public Items Tables { get; } = new();
        public Items InlineShapes { get; } = new();
        public Items ContentControls { get; } = new();
        public Items Comments { get; } = new();
        public Paragraphs Paragraphs => new(new(this));
    }

    public sealed record SourceDocument(Body Content, Shapes Shapes, SourceTables Tables, Tail Tail,
        int ProtectionType, bool TrackRevisions)
    {
        public Tail Range(int start, int end) => start == Tables[Tables.Count].Range.End && end == Content.End
            ? Tail : throw new ArgumentOutOfRangeException(nameof(start));
    }
    public sealed class SourceTables(SourceTable table)
    {
        public int Count => 2;
        public SourceTable this[int index] => index switch
        {
            1 => new(new(1)),
            2 => table,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
    }
    public sealed record SourceTable(TableRange Range);
    public sealed record TableRange(int End);

    public sealed record Anchor(int Start);
    public sealed record Shape(Anchor Anchor);
    public sealed class Shapes(Shape shape)
    {
        public int Count => 1;
        public Shape this[int index] => index == 1 ? shape : throw new ArgumentOutOfRangeException(nameof(index));
    }

    public sealed class Format
    {
        public int SpaceBeforeAuto { get; set; } = -1;
        public int SpaceAfterAuto { get; set; } = -1;
        public float SpaceBefore { get; set; } = 6f;
        public float SpaceAfter { get; set; } = 6f;
        public int LineSpacingRule { get; set; }
        public float LineSpacing { get; set; } = 12f;
    }
}
