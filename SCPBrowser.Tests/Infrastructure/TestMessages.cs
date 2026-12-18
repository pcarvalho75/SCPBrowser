using System.Collections;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// The messages one test raised. <see cref="AppMessageBox"/> keeps one record for the whole test process and every test
/// shares one dispatcher, so in a class that runs beside others "the messages since count N" holds their messages too,
/// and a clear empties theirs. <see cref="Start"/> begins a record of this test's own: every message raised from then on
/// in its flow of execution (its awaits, the dispatcher calls and the tasks it starts) is kept in it, and no other.
/// A record started inside another (a helper's, inside a test's) also passes its messages to the outer one.
/// </summary>
internal sealed class TestMessages : IReadOnlyList<AppMessage>, IDisposable
{
    private static readonly AsyncLocal<TestMessages?> Current = new();
    private readonly List<AppMessage> _messages = new();
    private readonly TestMessages? _outer;
    private bool _closed;

    static TestMessages() => AppMessageBox.Recorded += message => Current.Value?.Add(message);

    private TestMessages(TestMessages? outer) => _outer = outer;

    /// <summary>A new record for the rest of the calling flow; the flow's earlier record, if any, keeps receiving too.</summary>
    public static TestMessages Start()
    {
        var record = new TestMessages(Current.Value);
        Current.Value = record;
        return record;
    }

    private void Add(AppMessage message)
    {
        lock (_messages)
        {
            if (!_closed)
                _messages.Add(message);
        }
        _outer?.Add(message);
    }

    private AppMessage[] Snapshot()
    {
        lock (_messages) return _messages.ToArray();
    }

    public int Count
    {
        get { lock (_messages) return _messages.Count; }
    }

    public AppMessage this[int index]
    {
        get { lock (_messages) return _messages[index]; }
    }

    public IEnumerator<AppMessage> GetEnumerator() => ((IEnumerable<AppMessage>)Snapshot()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Ends this record in the flow: later messages go to the record that was current before it.</summary>
    public void Dispose()
    {
        // A queued callback may still hold this record in its captured execution context.
        lock (_messages) _closed = true;
        if (ReferenceEquals(Current.Value, this))
            Current.Value = _outer;
    }
}
