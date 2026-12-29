using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RustServerMetrics.HarmonyPatches.Utility;

public class MetricsTimeStorage<TKey>(string metricKey, Action<StringBuilder, TKey> stringBuilderSerializer)
{
    // A key that has had no calls for this many serialize passes (about one per second) is removed,
    // so keys that are never seen again (e.g. MethodInfos from an unloaded plugin) don't accumulate.
    private const int IdlePassesBeforeEviction = 300;

    private sealed class Entry
    {
        public double Sum;
        public double Max;
        public int Count;
        public int IdlePasses;
    }

    // Entries are allocated once per key and reset after each serialize pass instead of clearing
    // the dictionary, so LogTime does a single lookup and no allocations once a key has been seen.
    private readonly Dictionary<TKey, Entry> _dict = new ();
    private readonly List<TKey> _evict = new();

    private readonly StringBuilder _sb = new();

    public void LogTime(TKey key, double milliseconds)
    {
        if (!MetricsLogger.IsReady)
            return;

        if (!_dict.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _dict.Add(key, entry);
        }

        entry.Sum += milliseconds;
        entry.Count++;
        if (milliseconds > entry.Max)
            entry.Max = milliseconds;
    }

    public void SerializeToStringBuilder()
    {
        if (!MetricsLogger.IsReady)
            return;

        var instance = MetricsLogger.Instance;
        var serverTag = instance.Configuration.ServerTag;
        var epochNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var item in _dict)
        {
            var entry = item.Value;
            if (entry.Count == 0)
            {
                if (++entry.IdlePasses >= IdlePassesBeforeEviction)
                    _evict.Add(item.Key);
                continue;
            }

            _sb.Clear();

            _sb.Append(metricKey);
            _sb.Append(",server=");
            _sb.Append(serverTag);

            stringBuilderSerializer.Invoke(_sb, item.Key);

            _sb.Append("\" duration=");
            _sb.Append(((float)entry.Sum).ToString(CultureInfo.InvariantCulture));
            _sb.Append(",count=");
            _sb.Append(entry.Count);
            _sb.Append("i,max=");
            _sb.Append(((float)entry.Max).ToString(CultureInfo.InvariantCulture));
            _sb.Append(" ");
            _sb.Append(epochNow);
            instance.AddToSendBuffer(_sb.ToString());

            entry.Sum = 0;
            entry.Max = 0;
            entry.Count = 0;
            entry.IdlePasses = 0;
        }

        if (_evict.Count == 0)
            return;

        foreach (var key in _evict)
            _dict.Remove(key);
        _evict.Clear();
    }
}
