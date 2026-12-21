namespace GuideMate.Vision;

/// <summary>按已解码字节数限制闲置底图。两路可同时读，载入和原生资源释放不占用缓存锁。</summary>
internal sealed class MapResourceCache<T>(long budget, Func<string, T> open, Func<T, long> size) : IDisposable
    where T : class, IDisposable
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _clock, _bytes;
    private bool _disposed;

    internal sealed class Entry(string key, Func<string, T> open)
    {
        internal readonly string Key = key;
        internal readonly Lazy<T> Resource = new(() => open(key));
        internal int Readers;
        internal long Stamp, Bytes;
        internal bool Pinned;
    }

    internal sealed class Lease(MapResourceCache<T> owner, Entry entry, T value) : IDisposable
    {
        private MapResourceCache<T>? _owner = owner;
        public T Value { get; } = value;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(entry);
    }

    internal long RetainedBytes { get { lock (_entries) return _bytes; } }

    internal Lease Acquire(string key, bool pin = false)
    {
        Entry entry;
        lock (_entries)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out entry!))
                _entries.Add(key, entry = new(key, open));
            // 只统计闲置项。再次借出期间不挤掉其他缓存，最后一位读者退出时按新尺寸计量。
            if (entry.Readers++ == 0)
            {
                _bytes -= entry.Bytes;
                entry.Bytes = 0;
            }
            entry.Stamp = ++_clock;
            entry.Pinned |= pin;
        }

        try { return new(this, entry, entry.Resource.Value); }
        catch { Release(entry); throw; }
    }

    private void Release(Entry entry)
    {
        List<T>? discard = null;
        lock (_entries)
        {
            if (--entry.Readers != 0) return;
            if (_disposed || !entry.Resource.IsValueCreated)
                Remove(entry, ref discard);
            else if (!entry.Pinned)
            {
                // 邻域可能在比较时才生成。最后一个使用者退出后重新计量。
                entry.Bytes = size(entry.Resource.Value);
                _bytes += entry.Bytes;
                while (_bytes > budget)
                {
                    Entry? oldest = null;
                    foreach (var candidate in _entries.Values)
                        if (!candidate.Pinned && candidate.Readers == 0 && (oldest == null || candidate.Stamp < oldest.Stamp))
                            oldest = candidate;
                    if (oldest == null) break;
                    Remove(oldest, ref discard);
                }
            }
        }
        if (discard != null) foreach (var value in discard) value.Dispose();
    }

    private void Remove(Entry entry, ref List<T>? discard)
    {
        _entries.Remove(entry.Key);
        _bytes -= entry.Bytes;
        if (entry.Resource.IsValueCreated) (discard ??= []).Add(entry.Resource.Value);
    }

    public void Dispose()
    {
        List<T>? discard = null;
        lock (_entries)
        {
            _disposed = true;
            foreach (var entry in _entries.Values.ToArray())
                if (entry.Readers == 0) Remove(entry, ref discard);
        }
        if (discard != null) foreach (var value in discard) value.Dispose();
    }
}
