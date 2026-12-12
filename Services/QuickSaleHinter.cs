using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Prometheus;

namespace Coflnet.Sky.Indexer;

/// <summary>Delivers a "check this seller soon" hint to the service that re-reads a player's auctions</summary>
public interface IQuickSaleHintSender
{
    Task SendAsync(string sellerId, CancellationToken token);
}

public class ProxyQuickSaleHintSender(IBaseApi api) : IQuickSaleHintSender
{
    public const string HintSource = "quickSale";

    public Task SendAsync(string sellerId, CancellationToken token)
        => api.BaseAhPlayerIdPostAsync(sellerId, HintSource, 0, token);
}

/// <summary>
/// Requests an early seller recheck for auctions sold quickly or between snapshots.
/// Call <see cref="Observe"/> before applying the batch to the active set.
/// </summary>
public class QuickSaleHinter
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WarnInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxFeedSilence = TimeSpan.FromMinutes(2);
    // Match the tombstone lifetime in ActiveAuctionSet.
    private static readonly TimeSpan RemovalMemory = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GlobalWindow = TimeSpan.FromMinutes(1);

    internal static readonly Counter Detected = Metrics.CreateCounter("sky_indexer_quick_sale_detected_total", "Sold events that look like a quick sale", "reason");
    internal static readonly Counter HintsSent = Metrics.CreateCounter("sky_indexer_quick_sale_hints_sent_total", "Seller hints successfully posted to the proxy");
    internal static readonly Counter HintsFailed = Metrics.CreateCounter("sky_indexer_quick_sale_hints_failed_total", "Seller hints that failed to post");
    internal static readonly Counter Suppressed = Metrics.CreateCounter("sky_indexer_quick_sale_hints_suppressed_total", "Hints skipped by a rate limit", "reason");
    internal static readonly Counter Ignored = Metrics.CreateCounter("sky_indexer_quick_sale_ignored_total", "Qualifying sales not evaluated because the active set was not trustworthy", "reason");

    private readonly object gate = new();
    private readonly ActiveAuctionSet set;
    private readonly IQuickSaleHintSender sender;
    private readonly QuickSaleOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;

    private readonly Dictionary<long, DateTime> handledSales = new();
    private readonly Dictionary<long, DateTime> recentlyRemoved = new();
    private readonly Dictionary<string, DateTime> lastHint = new();
    private readonly Queue<DateTime> hintTimes = new();
    private DateTime? lastFeedUpsert;
    private DateTime? warmupStart;
    private DateTime lastPrune;
    private DateTime lastWarning = DateTime.MinValue;
    private int failuresSinceWarning;

    public QuickSaleHinter(ActiveAuctionSet set, IQuickSaleHintSender sender, QuickSaleOptions options,
        TimeProvider time = null, ILogger logger = null)
    {
        this.set = set;
        this.sender = sender;
        this.options = options;
        this.time = time ?? TimeProvider.System;
        this.logger = logger ?? NullLogger.Instance;
        set.OnRemoved += RememberRemoval;
        set.OnUpserted += RememberFeedUpsert;
    }

    internal int TrackedRemovals { get { lock (gate) return recentlyRemoved.Count; } }
    internal int TrackedSellers { get { lock (gate) return lastHint.Count; } }

    /// <summary>Never throws, never waits for the post and never changes the batch or the set.</summary>
    public void Observe(IEnumerable<SaveAuction> batch)
    {
        try
        {
            Process(batch);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "quick sale check failed");
        }
    }

    /// <summary>Same as <see cref="Observe"/>, returns the started posts (for tests)</summary>
    internal IReadOnlyList<Task> Process(IEnumerable<SaveAuction> batch)
    {
        var posts = new List<Task>();
        if (batch == null)
            return posts;
        lock (gate)
        {
            var now = time.GetUtcNow().UtcDateTime;
            Prune(now);
            var phase = CurrentPhase(now); // also starts the warm-up clock, so it runs for every batch
            foreach (var sale in batch.Where(a => QuickSaleRules.IsCandidate(a, now, options)))
                HandleSale(sale, phase, now, posts);
        }
        return posts;
    }

    private void HandleSale(SaveAuction sale, string phase, DateTime now, List<Task> posts)
    {
        if (!handledSales.TryAdd(sale.UId, now))
            return; // the same sale reported again
        if (phase != null)
        {
            Ignored.WithLabels(phase).Inc();
            return;
        }
        set.TryGet(sale.UId, out var known);
        if (known == null && recentlyRemoved.ContainsKey(sale.UId))
        {
            Ignored.WithLabels("removed").Inc();
            return;
        }
        var reason = QuickSaleRules.Classify(sale, known, options);
        if (reason == null)
            return;
        Detected.WithLabels(QuickSaleRules.Label(reason.Value)).Inc();
        if (options.Enabled && sender != null)
            TryHint(sale.AuctioneerId, now, posts);
    }

    private void TryHint(string sellerId, DateTime now, List<Task> posts)
    {
        if (lastHint.TryGetValue(sellerId, out var last) && now - last < TimeSpan.FromSeconds(options.SellerIntervalSeconds))
        {
            Suppressed.WithLabels("seller_limit").Inc();
            return;
        }
        if (!TryTakeGlobalSlot(now))
        {
            Suppressed.WithLabels("global_limit").Inc();
            return;
        }
        lastHint[sellerId] = now;
        posts.Add(Task.Run(() => PostAsync(sellerId)));
    }

    private bool TryTakeGlobalSlot(DateTime now)
    {
        while (hintTimes.Count > 0 && now - hintTimes.Peek() >= GlobalWindow)
            hintTimes.Dequeue();
        if (hintTimes.Count >= options.MaxHintsPerMinute)
            return false;
        hintTimes.Enqueue(now);
        return true;
    }

    private async Task PostAsync(string sellerId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(SendTimeout);
            await sender.SendAsync(sellerId, timeout.Token);
            HintsSent.Inc();
        }
        catch (Exception e)
        {
            HintsFailed.Inc();
            WarnRateLimited(e);
        }
    }

    private void WarnRateLimited(Exception e)
    {
        int suppressed;
        lock (gate)
        {
            failuresSinceWarning++;
            var now = time.GetUtcNow().UtcDateTime;
            if (now - lastWarning < WarnInterval)
                return;
            lastWarning = now;
            suppressed = failuresSinceWarning;
            failuresSinceWarning = 0;
        }
        logger.LogWarning(e, "posting quick sale hints failed ({count} failures since the last message)", suppressed);
    }

    /// <summary>Returns the reason to skip detection, or null when the set is ready and fresh.</summary>
    private string CurrentPhase(DateTime now)
    {
        if (!set.IsReady)
            return "warmup";
        warmupStart ??= now;
        if (now - warmupStart.Value < TimeSpan.FromSeconds(options.WarmupSeconds))
            return "warmup";
        return IsFeedFresh(now) ? null : "set_stale";
    }

    private bool IsFeedFresh(DateTime now) => lastFeedUpsert != null && now - lastFeedUpsert.Value < MaxFeedSilence;

    /// <summary>Only upserts from the indexer feed count, the set's own expiry also touches <see cref="ActiveAuctionSet.LastChange"/></summary>
    private void RememberFeedUpsert(SaveAuction auction, string source)
    {
        if (source != "indexer")
            return;
        lock (gate)
            lastFeedUpsert = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>Only removals of auctions that can still be sold afterwards, not the sale itself or natural expiry</summary>
    private void RememberRemoval(long uid, RemoveReason reason)
    {
        if (reason is RemoveReason.Sold or RemoveReason.Expired)
            return;
        lock (gate)
        {
            var now = time.GetUtcNow().UtcDateTime;
            recentlyRemoved[uid] = now;
            Prune(now);
        }
    }

    private void Prune(DateTime now)
    {
        if (now - lastPrune < PruneInterval)
            return;
        lastPrune = now;
        RemoveOlderThan(handledSales, now, TimeSpan.FromSeconds(options.MaxAgeSeconds + 60));
        RemoveOlderThan(recentlyRemoved, now, RemovalMemory);
        RemoveOlderThan(lastHint, now, TimeSpan.FromSeconds(options.SellerIntervalSeconds));
    }

    private static void RemoveOlderThan<TKey>(Dictionary<TKey, DateTime> map, DateTime now, TimeSpan age)
    {
        foreach (var key in map.Where(p => now - p.Value >= age).Select(p => p.Key).ToList())
            map.Remove(key);
    }
}
