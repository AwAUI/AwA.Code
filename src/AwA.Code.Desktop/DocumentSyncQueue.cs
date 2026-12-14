using AwA.Arc;
using AwA.Code.Core;

namespace AwA.Code.Desktop;

// The receiver only needs the previous document's extent for a full replacement.
internal readonly record struct MirrorExtent(int Length, int EndLine, int EndColumn)
{
    public static MirrorExtent FromText(string text)
    {
        var (line, column) = TextDeltaCalculator.OffsetToLineColumn(text, text.Length);
        return new(text.Length, line, column);
    }

    public static MirrorExtent Capture(EditorDocument document)
    {
        int lines = document.LineCount;
        return new(document.Length - (document.EndOfLine.Length - 1) * (lines - 1), lines, document.GetLineMaxColumn(lines));
    }

    public TextDocumentContentChange ReplaceWith(string text) => new(new(1, 1, EndLine, EndColumn), 0, Length, text);
}

// Access is serialized by HostSession.StateLock. Only queued (not sending) flushes may be updated.
internal sealed class DocumentSyncQueue
{
    internal const int MaxDeltas = 128;
    internal const int MaxBytes = 1024 * 1024;
    private int count;
    private long bytes;
    private Pending? overflow;

    internal sealed class Pending
    {
        public EditorDocumentContentChangedEvent? Delta { get; init; }
        public EditorDocumentSnapshot? Snapshot { get; set; }
        public int WorkingCopyVersion { get; set; }
        public int ArcVersion { get; set; }
        public bool Dirty { get; set; }
        public MirrorExtent Extent { get; set; }
        public long Cost { get; init; }
    }

    // A null return means the existing queued flush now covers this edit.
    internal Pending? Push(EditorSession session, EditorDocumentContentChangedEvent? delta)
    {
        long cost = 256;
        if (delta is not null)
            foreach (var edit in delta.Changes) cost += 96 + 2L * edit.Text.Length;

        bool replace = delta is null || overflow is not null || count >= MaxDeltas || bytes + cost > MaxBytes;
        bool merged = overflow is not null;
        var item = overflow ?? new Pending { Delta = replace ? null : delta, Cost = replace ? 0 : cost };
        if (replace)
        {
            item.Snapshot = session.Buffer.CaptureTextSnapshot();
            overflow = item;
        }
        item.WorkingCopyVersion = session.Document.Version;
        item.ArcVersion = session.Buffer.Version;
        item.Dirty = session.Document.Dirty;
        item.Extent = MirrorExtent.Capture(session.Buffer);
        if (merged) return null;
        count++;
        bytes += item.Cost;
        return item;
    }

    // Saves, structural updates and explicit barriers must keep their ordering.
    internal void Seal() => overflow = null;

    internal void BeginSend(Pending item)
    {
        if (ReferenceEquals(overflow, item)) Seal();
        count--;
        bytes -= item.Cost;
    }
}
