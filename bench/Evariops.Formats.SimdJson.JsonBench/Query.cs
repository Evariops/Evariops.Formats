using System.Globalization;
using System.Text;

namespace Evariops.Formats.SimdJson.JsonBench;

/// <summary>
/// JSONBench's five queries, written by hand on the parsed documents. Each thread has its own instance, which adds the
/// valid documents the thread parses; <see cref="Merge"/> then combines the threads' parts into the result, one
/// tab-separated row per line, in the order of the query's <c>ORDER BY</c>.
/// </summary>
/// <remarks>
/// They read the five fields that the SQL versions read: <c>kind</c>, <c>commit.operation</c>, <c>commit.collection</c>,
/// <c>did</c> and <c>time_us</c>. A field that is missing, or not of the expected type, is SQL's NULL. Keys stay UTF-8
/// bytes in <see cref="Utf8Table{TValue}"/>s, and compare as bytes, as in ClickHouse and DataFusion. The keys that grow
/// with the data (the users) are split over <see cref="Partitions"/> partitions by their hash, so that the threads'
/// parts merge one partition per thread.
/// </remarks>
internal abstract class Query
{
    public const int Count = 5;

    private const int Partitions = 64;

    public static Query Create(int number) => number switch
    {
        1 => new EventCounts(),
        2 => new EventUsers(),
        3 => new EventsPerHour(),
        4 => new FirstPosts(),
        5 => new ActivitySpans(),
        _ => throw new ArgumentOutOfRangeException(nameof(number)),
    };

    /// <summary>Adds a valid document, its root an object.</summary>
    public abstract void Add(SimdJsonElement root);

    /// <summary>The result of the query from the parts of all threads.</summary>
    public static List<string> Merge(Query[] parts) => parts[0].MergeParts(parts);

    protected abstract List<string> MergeParts(Query[] parts);

    // SELECT commit.collection AS event, count() AS count FROM bluesky GROUP BY event ORDER BY count DESC
    private sealed class EventCounts : Query
    {
        private readonly Utf8Table<long> _counts = new();

        public override void Add(SimdJsonElement root)
        {
            ReadOnlySpan<byte> collection = default;
            bool hasEvent = TryGetCommit(root, out SimdJsonElement commit) && TryGetString(commit, "collection"u8, out collection);
            _counts.GetOrAdd(hasEvent ? collection : NullUtf8Key, out _)++;
        }

        protected override List<string> MergeParts(Query[] parts)
        {
            var rows = new Utf8Table<long>();
            foreach (EventCounts part in parts.Cast<EventCounts>())
            {
                for (int i = 0; i < part._counts.Count; i++)
                {
                    rows.GetOrAdd(part._counts.KeyAt(i), part._counts.HashAt(i), out _) += part._counts.ValueAt(i);
                }
            }
            return Enumerable.Range(0, rows.Count)
                .Select(i => (Event: rows.KeyAt(i).ToArray(), Count: rows.ValueAt(i)))
                .OrderByDescending(r => r.Count).ThenBy(r => r.Event, ByteOrder)
                .Select(r => $"{Text(r.Event)}\t{r.Count}").ToList();
        }
    }

    // SELECT commit.collection AS event, count() AS count, count(DISTINCT did) AS users FROM bluesky
    // WHERE kind = 'commit' AND commit.operation = 'create' GROUP BY event ORDER BY count DESC
    private sealed class EventUsers : Query
    {
        private readonly Utf8Table<long> _counts = new();

        // The distinct (event, user) pairs: the event's length (-1 for NULL), the event, then the user.
        private readonly Utf8Table<byte>[] _pairs = NewPartitions<Utf8Table<byte>>();
        private byte[] _key = new byte[256];

        public override void Add(SimdJsonElement root)
        {
            if (!IsCreate(root, out SimdJsonElement commit))
            {
                return;
            }
            bool hasEvent = TryGetString(commit, "collection"u8, out ReadOnlySpan<byte> collection);
            _counts.GetOrAdd(hasEvent ? collection : NullUtf8Key, out _)++;
            if (!TryGetString(root, "did"u8, out ReadOnlySpan<byte> did))
            {
                return;   // count(DISTINCT) leaves NULL out
            }
            int length = 4 + collection.Length + did.Length;
            if (length > _key.Length)
            {
                _key = new byte[Math.Max(length, _key.Length * 2)];
            }
            BitConverter.TryWriteBytes(_key, hasEvent ? collection.Length : -1);
            collection.CopyTo(_key.AsSpan(4));
            did.CopyTo(_key.AsSpan(4 + collection.Length));
            ReadOnlySpan<byte> key = _key.AsSpan(0, length);
            int hash = Utf8Table.Hash(key);
            _pairs[Partition(hash)].GetOrAdd(key, hash, out _);
        }

        protected override List<string> MergeParts(Query[] parts)
        {
            EventUsers[] all = parts.Cast<EventUsers>().ToArray();

            // The distinct users of each event, one partition of the pairs per thread.
            var users = new Utf8Table<long>[Partitions];
            Parallel.For(0, Partitions, p =>
            {
                var pairs = new Utf8Table<byte>();
                var counts = new Utf8Table<long>();
                foreach (EventUsers part in all)
                {
                    Utf8Table<byte> table = part._pairs[p];
                    for (int i = 0; i < table.Count; i++)
                    {
                        ReadOnlySpan<byte> pair = table.KeyAt(i);
                        pairs.GetOrAdd(pair, table.HashAt(i), out bool exists);
                        if (!exists)
                        {
                            int eventLength = BitConverter.ToInt32(pair);
                            counts.GetOrAdd(eventLength < 0 ? NullUtf8Key : pair.Slice(4, eventLength), out _)++;
                        }
                    }
                }
                users[p] = counts;
            });

            var rows = new Utf8Table<(long Count, long Users)>();
            foreach (EventUsers part in all)
            {
                for (int i = 0; i < part._counts.Count; i++)
                {
                    rows.GetOrAdd(part._counts.KeyAt(i), part._counts.HashAt(i), out _).Count += part._counts.ValueAt(i);
                }
            }
            foreach (Utf8Table<long> partition in users)
            {
                for (int i = 0; i < partition.Count; i++)
                {
                    rows.GetOrAdd(partition.KeyAt(i), partition.HashAt(i), out _).Users += partition.ValueAt(i);
                }
            }
            return Enumerable.Range(0, rows.Count)
                .Select(i => (Event: rows.KeyAt(i).ToArray(), rows.ValueAt(i).Count, rows.ValueAt(i).Users))
                .OrderByDescending(r => r.Count).ThenBy(r => r.Event, ByteOrder)
                .Select(r => $"{Text(r.Event)}\t{r.Count}\t{r.Users}").ToList();
        }
    }

    // SELECT commit.collection AS event, toHour(time_us as UTC) AS hour_of_day, count() AS count FROM bluesky
    // WHERE kind = 'commit' AND commit.operation = 'create'
    //   AND commit.collection IN ('app.bsky.feed.post', 'app.bsky.feed.repost', 'app.bsky.feed.like')
    // GROUP BY event, hour_of_day ORDER BY hour_of_day, event
    private sealed class EventsPerHour : Query
    {
        private static readonly string[] s_events = ["app.bsky.feed.post", "app.bsky.feed.repost", "app.bsky.feed.like"];

        // [event, hour]; hour 24 is a NULL time.
        private readonly long[,] _counts = new long[3, 25];

        public override void Add(SimdJsonElement root)
        {
            if (!IsCreate(root, out SimdJsonElement commit) || !commit.TryGetProperty("collection"u8, out SimdJsonElement collection)
                || collection.ValueKind != SimdJsonValueKind.String)
            {
                return;
            }
            int e = collection.ValueEquals("app.bsky.feed.post"u8) ? 0
                : collection.ValueEquals("app.bsky.feed.repost"u8) ? 1
                : collection.ValueEquals("app.bsky.feed.like"u8) ? 2
                : -1;
            if (e < 0)
            {
                return;
            }
            _counts[e, TryGetInt64(root, "time_us"u8, out long time) ? HourOfDay(time) : 24]++;
        }

        protected override List<string> MergeParts(Query[] parts)
        {
            var rows = new List<string>();
            for (int hour = 0; hour < 25; hour++)
            {
                // ORDER BY hour_of_day, event: the events in the order of their names.
                foreach (int e in Enumerable.Range(0, 3).OrderBy(e => s_events[e], StringComparer.Ordinal))
                {
                    long count = parts.Cast<EventsPerHour>().Sum(p => p._counts[e, hour]);
                    if (count > 0)
                    {
                        rows.Add($"{s_events[e]}\t{(hour == 24 ? "NULL" : hour.ToString(CultureInfo.InvariantCulture))}\t{count}");
                    }
                }
            }
            return rows;
        }

        private static int HourOfDay(long microseconds)
        {
            long hours = Math.DivRem(microseconds, 3_600_000_000L, out long rest);
            if (rest < 0)
            {
                hours--;
            }
            return (int)(((hours % 24) + 24) % 24);
        }
    }

    // SELECT did AS user_id, min(time_us as a timestamp) AS first_post_ts FROM bluesky
    // WHERE kind = 'commit' AND commit.operation = 'create' AND commit.collection = 'app.bsky.feed.post'
    // GROUP BY user_id ORDER BY first_post_ts ASC LIMIT 3
    private sealed class FirstPosts : Query
    {
        private readonly Utf8Table<(long Min, long Max)>[] _users = NewPartitions<Utf8Table<(long Min, long Max)>>();

        public override void Add(SimdJsonElement root) => AddPost(root, _users);

        protected override List<string> MergeParts(Query[] parts) =>
            TopUsers(parts.Cast<FirstPosts>().Select(p => p._users).ToArray(), span => span.Min, descending: false)
                .Select(u => $"{u.User}\t{Timestamp(u.Value)}")
                .ToList();
    }

    // SELECT did AS user_id, (max(time_us) - min(time_us)) / 1000 AS activity_span FROM bluesky
    // WHERE kind = 'commit' AND commit.operation = 'create' AND commit.collection = 'app.bsky.feed.post'
    // GROUP BY user_id ORDER BY activity_span DESC LIMIT 3
    private sealed class ActivitySpans : Query
    {
        private readonly Utf8Table<(long Min, long Max)>[] _users = NewPartitions<Utf8Table<(long Min, long Max)>>();

        public override void Add(SimdJsonElement root) => AddPost(root, _users);

        protected override List<string> MergeParts(Query[] parts) =>
            TopUsers(parts.Cast<ActivitySpans>().Select(p => p._users).ToArray(), span => (span.Max - span.Min) / 1000, descending: true)
                .Select(u => $"{u.User}\t{u.Value}")
                .ToList();
    }

    /// <summary>Queries 4 and 5: the first and last post of each user, by partition of the users.</summary>
    private static void AddPost(SimdJsonElement root, Utf8Table<(long Min, long Max)>[] users)
    {
        if (!IsCreate(root, out SimdJsonElement commit) || !commit.TryGetProperty("collection"u8, out SimdJsonElement collection)
            || collection.ValueKind != SimdJsonValueKind.String || !collection.ValueEquals("app.bsky.feed.post"u8))
        {
            return;
        }
        ReadOnlySpan<byte> did = TryGetString(root, "did"u8, out ReadOnlySpan<byte> d) ? d : NullUtf8Key;
        int hash = Utf8Table.Hash(did);
        ref (long Min, long Max) span = ref users[Partition(hash)].GetOrAdd(did, hash, out bool exists);
        if (!exists)
        {
            span = (long.MaxValue, long.MinValue);
        }
        if (TryGetInt64(root, "time_us"u8, out long time))
        {
            span = (Math.Min(span.Min, time), Math.Max(span.Max, time));
        }
    }

    /// <summary>
    /// Queries 4 and 5: the three users first in the order of <paramref name="valueOf"/>, then of their name. Each
    /// thread merges one partition of the users and keeps its three first; the result is the three first of those.
    /// A user whose posts all lack a time has a NULL value, which sorts last, past the three.
    /// </summary>
    private static List<(string User, long Value)> TopUsers(
        Utf8Table<(long Min, long Max)>[][] parts, Func<(long Min, long Max), long> valueOf, bool descending)
    {
        const int Limit = 3;
        var candidates = new List<(byte[] User, long Value)>[Partitions];
        Parallel.For(0, Partitions, p =>
        {
            var users = new Utf8Table<(long Min, long Max)>();
            foreach (Utf8Table<(long Min, long Max)>[] part in parts)
            {
                Utf8Table<(long Min, long Max)> table = part[p];
                for (int i = 0; i < table.Count; i++)
                {
                    (long Min, long Max) span = table.ValueAt(i);
                    ref (long Min, long Max) total = ref users.GetOrAdd(table.KeyAt(i), table.HashAt(i), out bool exists);
                    total = exists ? (Math.Min(total.Min, span.Min), Math.Max(total.Max, span.Max)) : span;
                }
            }
            var top = new List<(byte[] User, long Value)>(Limit + 1);
            for (int i = 0; i < users.Count; i++)
            {
                (long Min, long Max) span = users.ValueAt(i);
                if (span.Min == long.MaxValue)
                {
                    continue;
                }
                long value = valueOf(span);
                if (top.Count == Limit && Compare(users.KeyAt(i), value, top[^1].User, top[^1].Value, descending) >= 0)
                {
                    continue;
                }
                byte[] user = users.KeyAt(i).ToArray();
                int at = top.Count;
                while (at > 0 && Compare(user, value, top[at - 1].User, top[at - 1].Value, descending) < 0)
                {
                    at--;
                }
                top.Insert(at, (user, value));
                if (top.Count > Limit)
                {
                    top.RemoveAt(Limit);
                }
            }
            candidates[p] = top;
        });
        return candidates.SelectMany(c => c)
            .Order(Comparer<(byte[] User, long Value)>.Create((a, b) => Compare(a.User, a.Value, b.User, b.Value, descending)))
            .Take(Limit)
            .Select(u => (Text(u.User), u.Value))
            .ToList();
    }

    private static int Compare(ReadOnlySpan<byte> user, long value, ReadOnlySpan<byte> otherUser, long otherValue, bool descending)
    {
        int order = descending ? otherValue.CompareTo(value) : value.CompareTo(otherValue);
        return order != 0 ? order : user.SequenceCompareTo(otherUser);
    }

    /// <summary>The key of a NULL event or user: never valid UTF-8, so never a JSON string.</summary>
    private static ReadOnlySpan<byte> NullUtf8Key => [0xFF, 0xFF];

    private static string Text(ReadOnlySpan<byte> key) => key.SequenceEqual(NullUtf8Key) ? "NULL" : Encoding.UTF8.GetString(key);

    private static readonly Comparer<byte[]> ByteOrder = Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b));

    private static T[] NewPartitions<T>() where T : new()
    {
        var partitions = new T[Partitions];
        for (int i = 0; i < partitions.Length; i++)
        {
            partitions[i] = new T();
        }
        return partitions;
    }

    private static int Partition(int hash) => (int)((uint)hash >> 26);

    private static bool TryGetCommit(SimdJsonElement root, out SimdJsonElement commit) =>
        root.TryGetProperty("commit"u8, out commit) && commit.ValueKind == SimdJsonValueKind.Object;

    /// <summary>Whether the event creates a record: <c>kind = 'commit' AND commit.operation = 'create'</c>.</summary>
    private static bool IsCreate(SimdJsonElement root, out SimdJsonElement commit)
    {
        commit = default;
        return root.TryGetProperty("kind"u8, out SimdJsonElement kind) && kind.ValueKind == SimdJsonValueKind.String
            && kind.ValueEquals("commit"u8)
            && TryGetCommit(root, out commit)
            && commit.TryGetProperty("operation"u8, out SimdJsonElement operation) && operation.ValueKind == SimdJsonValueKind.String
            && operation.ValueEquals("create"u8);
    }

    private static bool TryGetString(SimdJsonElement obj, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        if (obj.TryGetProperty(name, out SimdJsonElement element) && element.ValueKind == SimdJsonValueKind.String)
        {
            value = element.GetUtf8String();
            return true;
        }
        value = default;
        return false;
    }

    private static bool TryGetInt64(SimdJsonElement obj, ReadOnlySpan<byte> name, out long value)
    {
        value = 0;
        return obj.TryGetProperty(name, out SimdJsonElement element) && element.ValueKind == SimdJsonValueKind.Number
            && element.TryGetInt64(out value);
    }

    /// <summary>A time in microseconds since the epoch, as a UTC timestamp to the microsecond.</summary>
    private static string Timestamp(long microseconds) =>
        DateTime.UnixEpoch.AddTicks(microseconds * 10).ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
}

/// <summary>The hash of the keys of <see cref="Utf8Table{TValue}"/>.</summary>
internal static class Utf8Table
{
    public static int Hash(ReadOnlySpan<byte> key)
    {
        var hash = new HashCode();
        hash.AddBytes(key);
        return hash.ToHashCode();
    }
}

/// <summary>
/// A hash table keyed by byte strings. A new key is copied into one growing array rather than into an array of its
/// own: millions of keys make a few arrays without references, which the garbage collector does not trace, where
/// millions of small arrays would stretch every collection. Entries keep their key's hash, so that a merge of two
/// tables hashes nothing again.
/// </summary>
internal sealed class Utf8Table<TValue> where TValue : unmanaged
{
    private struct Entry
    {
        public int Hash;
        public int Next;     // the next entry of the same bucket, -1 for none
        public int Offset;   // of the key in _bytes
        public int Length;
    }

    private int[] _buckets = new int[16];   // the first entry of each bucket, plus one: 0 for none
    private Entry[] _entries = new Entry[16];
    private TValue[] _values = new TValue[16];
    private byte[] _bytes = new byte[1024];
    private int _used;

    public int Count { get; private set; }

    public ReadOnlySpan<byte> KeyAt(int index)
    {
        ref Entry entry = ref _entries[index];
        return _bytes.AsSpan(entry.Offset, entry.Length);
    }

    public int HashAt(int index) => _entries[index].Hash;

    public ref TValue ValueAt(int index) => ref _values[index];

    public ref TValue GetOrAdd(ReadOnlySpan<byte> key, out bool exists) => ref GetOrAdd(key, Utf8Table.Hash(key), out exists);

    /// <summary>The value of the key, added as <c>default</c> if the table did not have the key.</summary>
    public ref TValue GetOrAdd(ReadOnlySpan<byte> key, int hash, out bool exists)
    {
        ref int bucket = ref _buckets[hash & (_buckets.Length - 1)];
        for (int i = bucket - 1; i >= 0; i = _entries[i].Next)
        {
            ref Entry entry = ref _entries[i];
            if (entry.Hash == hash && _bytes.AsSpan(entry.Offset, entry.Length).SequenceEqual(key))
            {
                exists = true;
                return ref _values[i];
            }
        }
        exists = false;
        if (Count == _entries.Length)
        {
            Grow();
            bucket = ref _buckets[hash & (_buckets.Length - 1)];
        }
        if (_bytes.Length - _used < key.Length)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _used + key.Length));
        }
        key.CopyTo(_bytes.AsSpan(_used));
        int index = Count++;
        _entries[index] = new Entry { Hash = hash, Next = bucket - 1, Offset = _used, Length = key.Length };
        _used += key.Length;
        bucket = index + 1;
        return ref _values[index];
    }

    private void Grow()
    {
        int size = _entries.Length * 2;
        Array.Resize(ref _entries, size);
        Array.Resize(ref _values, size);
        _buckets = new int[size];
        for (int i = 0; i < Count; i++)
        {
            ref int bucket = ref _buckets[_entries[i].Hash & (size - 1)];
            _entries[i].Next = bucket - 1;
            bucket = i + 1;
        }
    }
}
