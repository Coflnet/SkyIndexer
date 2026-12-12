using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Coflnet.Sky.Indexer;

public class QuickSaleRulesTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly QuickSaleOptions Options = new();
    private const string Seller = "0123456789abcdef0123456789abcdef";

    private static SaveAuction Sale(long price = 2_000_000, int endOffsetSeconds = -10, bool bin = true, string seller = Seller)
        => new() { UId = 1, Bin = bin, HighestBidAmount = price, End = Now.AddSeconds(endOffsetSeconds), AuctioneerId = seller };

    [Test]
    public void RecentBinSaleAboveMinimumIsCandidate()
        => Assert.That(QuickSaleRules.IsCandidate(Sale(), Now, Options), Is.True);

    [TestCase(1_000_000L, true)]
    [TestCase(999_999L, false)]
    [TestCase(0L, false)]
    public void PriceBoundary(long price, bool expected)
        => Assert.That(QuickSaleRules.IsCandidate(Sale(price: price), Now, Options), Is.EqualTo(expected));

    [TestCase(-180, true)]
    [TestCase(-181, false)]
    [TestCase(5, true)]
    [TestCase(6, false)]
    public void SaleTimeBoundary(int endOffsetSeconds, bool expected)
        => Assert.That(QuickSaleRules.IsCandidate(Sale(endOffsetSeconds: endOffsetSeconds), Now, Options), Is.EqualTo(expected));

    [Test]
    public void NonBinIsNoCandidate()
        => Assert.That(QuickSaleRules.IsCandidate(Sale(bin: false), Now, Options), Is.False);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("0123456789abcdef0123456789abcde")]
    [TestCase("0123456789abcdef0123456789abcdef0")]
    [TestCase("0123456789abcdef0123456789abcdeg")]
    [TestCase("0123456789abcdef-123456789abcdef")]
    public void InvalidSellerIsNoCandidate(string seller)
        => Assert.That(QuickSaleRules.IsCandidate(Sale(seller: seller), Now, Options), Is.False);

    [Test]
    public void AnonymisedSellerIsNoCandidate()
    {
        var masked = PlayerOptOut.AnonymousUuidPrefix + "A7";
        Assert.That(QuickSaleRules.IsCandidate(Sale(seller: masked), Now, Options), Is.False);
    }

    [Test]
    public void NeverActiveIsQuickSale()
        => Assert.That(QuickSaleRules.Classify(Sale(), null, Options), Is.EqualTo(QuickSaleReason.NeverActive));

    [TestCase(25, QuickSaleReason.SoldQuickly)]
    [TestCase(0, QuickSaleReason.SoldQuickly)]
    [TestCase(26, null)]
    [TestCase(-1, null)]
    public void ActiveAuctionListedSecondsBeforeSale(int listedSeconds, QuickSaleReason? expected)
    {
        var sale = Sale();
        var active = new SaveAuction { Start = sale.End.AddSeconds(-listedSeconds) };
        Assert.That(QuickSaleRules.Classify(sale, active, Options), Is.EqualTo(expected));
    }

    [Test]
    public void ActiveAuctionWithoutKnownStartIsNoQuickSale()
        => Assert.That(QuickSaleRules.Classify(Sale(), new SaveAuction(), Options), Is.Null);

    [TestCase(25, QuickSaleReason.SoldQuickly)]
    [TestCase(26, null)]
    public void SaleCarryingItsOwnStartIsClassifiedByIt(int listedSeconds, QuickSaleReason? expected)
    {
        var sale = Sale();
        sale.Start = sale.End.AddSeconds(-listedSeconds);
        Assert.That(QuickSaleRules.Classify(sale, null, Options), Is.EqualTo(expected));
    }

    [Test]
    public void NeverActiveAuctionWithYearOneStartIsQuickSale()
    {
        var sale = Sale();
        sale.Start = default;
        sale.StartingBid = 0;
        Assert.That(QuickSaleRules.Classify(sale, null, Options), Is.EqualTo(QuickSaleReason.NeverActive));
    }

    [TestCase(0, 1)]
    [TestCase(60, 86400)]
    public void OptionsDefaultsAndOverrides(int maxFuture, int sellerInterval)
    {
        var empty = QuickSaleOptions.FromConfig(new ConfigurationBuilder().Build());
        Assert.That(empty, Is.EqualTo(new QuickSaleOptions()));
        Assert.That((empty.Enabled, empty.MaxFutureSeconds, empty.SellerIntervalSeconds, empty.MaxHintsPerMinute),
            Is.EqualTo((false, 5, 900, 5)));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["QUICK_SALE_HINT:ENABLED"] = "true",
            ["QUICK_SALE_HINT:MIN_PRICE"] = "5",
            ["QUICK_SALE_HINT:MAX_LISTED_SECONDS"] = "6",
            ["QUICK_SALE_HINT:MAX_AGE_SECONDS"] = "7",
            ["QUICK_SALE_HINT:WARMUP_SECONDS"] = "8",
            ["QUICK_SALE_HINT:MAX_HINTS_PER_MINUTE"] = "9",
            ["QUICK_SALE_HINT:MAX_FUTURE_SECONDS"] = maxFuture.ToString(),
            ["QUICK_SALE_HINT:SELLER_INTERVAL_SECONDS"] = sellerInterval.ToString(),
        }).Build();
        var options = QuickSaleOptions.FromConfig(config);
        Assert.That(options, Is.EqualTo(new QuickSaleOptions
        {
            Enabled = true, MinPrice = 5, MaxListedSeconds = 6, MaxAgeSeconds = 7, WarmupSeconds = 8,
            MaxHintsPerMinute = 9, MaxFutureSeconds = maxFuture, SellerIntervalSeconds = sellerInterval
        }));
        Assert.That(QuickSaleRules.IsCandidate(Sale(endOffsetSeconds: maxFuture), Now, options), Is.True);
        Assert.That(QuickSaleRules.IsCandidate(Sale(endOffsetSeconds: maxFuture + 1), Now, options), Is.False);
    }

    [Test]
    public void ShippedAppsettingsMatchCodeDefaults()
    {
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        Assert.That(QuickSaleOptions.FromConfig(config), Is.EqualTo(new QuickSaleOptions()));
    }

    [TestCase("-1", "0")]
    [TestCase("61", "86401")]
    public void OutOfRangeAndUnparsableValuesFallBackToDefaultsWithOneWarningEach(string maxFuture, string sellerInterval)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["QUICK_SALE_HINT:ENABLED"] = "invalid",
            ["QUICK_SALE_HINT:MIN_PRICE"] = "-5",
            ["QUICK_SALE_HINT:MAX_LISTED_SECONDS"] = "0",
            ["QUICK_SALE_HINT:MAX_AGE_SECONDS"] = "2147483647",
            ["QUICK_SALE_HINT:WARMUP_SECONDS"] = "abc",
            ["QUICK_SALE_HINT:MAX_HINTS_PER_MINUTE"] = "100000",
            ["QUICK_SALE_HINT:MAX_FUTURE_SECONDS"] = maxFuture,
            ["QUICK_SALE_HINT:SELLER_INTERVAL_SECONDS"] = sellerInterval,
        }).Build();
        var logger = new WarningCounter();
        var options = QuickSaleOptions.FromConfig(config, logger);
        Assert.That(options, Is.EqualTo(new QuickSaleOptions()));
        Assert.That(logger.Warnings, Is.EqualTo(8));
        Assert.DoesNotThrow(() => _ = TimeSpan.FromSeconds(options.MaxAgeSeconds + 60));
    }

    private class WarningCounter : ILogger
    {
        public int Warnings;
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings++;
        }
    }
}

public class QuickSaleHinterTests
{
    private class FakeTime : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
        public DateTime Utc => now.UtcDateTime;
    }

    private class RecordingSender : IQuickSaleHintSender
    {
        public readonly List<string> Sellers = new();
        public Func<string, Task> Behaviour = _ => Task.CompletedTask;

        public Task SendAsync(string sellerId, CancellationToken token)
        {
            lock (Sellers)
                Sellers.Add(sellerId);
            return Behaviour(sellerId);
        }
    }

    private class CountingLogger : ILogger
    {
        public int Warnings;
        public int Infos;
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Interlocked.Increment(ref Warnings);
            if (logLevel == LogLevel.Information) Interlocked.Increment(ref Infos);
        }
    }

    private const string SellerA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SellerB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private FakeTime time;
    private ActiveAuctionSet set;
    private RecordingSender sender;
    private CountingLogger logger;
    private QuickSaleOptions options;
    private long nextUid;

    [SetUp]
    public void Setup()
    {
        time = new FakeTime();
        set = new ActiveAuctionSet();
        sender = new RecordingSender();
        logger = new CountingLogger();
        options = new QuickSaleOptions { Enabled = true };
        nextUid = 100;
    }

    private QuickSaleHinter Hinter(bool ready = true, bool warmedUp = true, bool feed = true, IConfiguration config = null)
    {
        var hinter = config == null
            ? new QuickSaleHinter(set, sender, options, time, logger)
            : QuickSaleHinterFactory.Create(config, set, logger, time);
        if (ready)
            set.MarkReady();
        hinter.Process([]); // starts the warm-up clock like the first batch after startup
        if (ready && warmedUp)
            time.Advance(TimeSpan.FromSeconds(options.WarmupSeconds + 1));
        if (feed)
            FeedUpsert();
        return hinter;
    }

    /// <summary>An auction arriving through the indexer feed</summary>
    private void FeedUpsert()
    {
        var listing = new SaveAuction
        {
            UId = ++nextUid, Uuid = "f", Tag = "TAG", AuctioneerId = SellerB, Bin = true,
            Start = DateTime.UtcNow, End = DateTime.UtcNow.AddHours(1), Bids = new(), Enchantments = new(), Context = new()
        };
        Assert.That(set.Upsert(listing, "indexer"), Is.True);
    }

    private SaveAuction Sale(string seller = SellerA, long uid = 0, long price = 2_000_000, int endOffsetSeconds = -5)
        => new()
        {
            UId = uid == 0 ? ++nextUid : uid, Uuid = "u", Bin = true, HighestBidAmount = price,
            End = time.Utc.AddSeconds(endOffsetSeconds), AuctioneerId = seller, Bids = new()
        };

    private void AddActive(SaveAuction sale, int listedSecondsBeforeSale)
    {
        var active = new SaveAuction
        {
            UId = sale.UId, Uuid = sale.Uuid, Tag = "TAG", AuctioneerId = sale.AuctioneerId, Bin = true,
            Start = sale.End.AddSeconds(-listedSecondsBeforeSale), End = DateTime.UtcNow.AddHours(1),
            Bids = new(), Enchantments = new(), Context = new()
        };
        Assert.That(set.Upsert(active, "test"), Is.True);
    }

    private static async Task Run(IReadOnlyList<Task> posts) => await Task.WhenAll(posts);

    private static double Value(Prometheus.Counter c) => c.Value;
    private static double Suppressed(string reason) => QuickSaleHinter.Suppressed.WithLabels(reason).Value;
    private static double Value(Prometheus.Counter c, string label) => c.WithLabels(label).Value;

    [Test]
    public async Task NeverActiveSaleHintsSellerOnce()
    {
        var hinter = Hinter();
        var before = Value(QuickSaleHinter.Detected, "never_active");
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.EqualTo(new[] { SellerA }));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(before + 1));
    }

    [Test, NonParallelizable]
    public async Task HttpImportLeavesDetectionForLiveIngestion()
    {
        // Keep the sale recent for detection but outside ToDb's four-day persistence window.
        time.Advance(TimeSpan.FromDays(-5));
        options = options with { Enabled = false };
        var indexer = new Indexer(null, null, null, null, null, null, quickSaleHinter: Hinter());
        var controller = new Controllers.AuctionsController(null, null, null, indexer, null);
        var sale = Sale();
        var data = MessagePack.MessagePackSerializer.Serialize(new List<SaveAuction> { sale });
        var before = Value(QuickSaleHinter.Detected, "never_active");
        var previousId = Indexer.highestPlayerId;
        try
        {
            Indexer.highestPlayerId = 2; // Skip loading players from the database.
            Assert.That(await controller.Import(Convert.ToBase64String(data)), Is.EqualTo(1));
            Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(before));

            await indexer.ToDb([sale], live: true);
            Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(before + 1));
        }
        finally
        {
            Indexer.highestPlayerId = previousId;
        }
    }

    [TestCase(1_000_000L, true)]
    [TestCase(999_999L, false)]
    public async Task SaleWithPriceOnlyInBidsUsesHighestBid(long highestBid, bool expectedHint)
    {
        var hinter = Hinter();
        var sale = Sale(price: 0);
        sale.Bids = [new SaveBids { Amount = highestBid }, new SaveBids { Amount = 500_000 }];

        await Run(hinter.Process([sale]));

        Assert.That(sender.Sellers, Is.EqualTo(expectedHint ? new[] { SellerA } : Array.Empty<string>()));
    }

    [Test]
    public async Task SaleListedForTwentyFiveSecondsHints()
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 25);
        var before = Value(QuickSaleHinter.Detected, "sold_quickly");
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(1));
        Assert.That(Value(QuickSaleHinter.Detected, "sold_quickly"), Is.EqualTo(before + 1));
    }

    [Test]
    public async Task SaleListedForTwentySixSecondsDoesNotHint()
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 26);
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task ActiveAuctionWithoutKnownStartDoesNotHint()
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 5);
        set.TryGet(sale.UId, out var stored);
        stored.Start = default;
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task NonBinSaleDoesNotHint()
    {
        var hinter = Hinter();
        var sale = Sale();
        sale.Bin = false;
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task CheapOldFutureAndInvalidSellerSalesDoNotHint()
    {
        var hinter = Hinter();
        await Run(hinter.Process([
            Sale(price: 999_999), Sale(endOffsetSeconds: -181), Sale(endOffsetSeconds: 6),
            Sale(seller: "short"), Sale(price: 0)]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task SameSoldEventTwiceHintsOnce()
    {
        var hinter = Hinter();
        var sale = Sale();
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        await Run(hinter.Process([sale]));
        // the second report arrives after the first one removed the auction from the set
        set.Remove(sale.UId, RemoveReason.Sold);
        time.Advance(TimeSpan.FromSeconds(1));
        await Run(hinter.Process([sale]));
        await Run(hinter.Process([sale, sale]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(1));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected + 1));
    }

    [Test]
    public async Task AuctionRemovedBySummaryIsIgnored()
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 300);
        set.Remove(sale.UId, RemoveReason.Summary);
        var ignored = Value(QuickSaleHinter.Ignored, "removed");
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Ignored, "removed"), Is.EqualTo(ignored + 1));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected));
    }

    [Test]
    public async Task DecisionUsesStateBeforeTheBatchIsApplied()
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 20);
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(1), "listed 20s before the sale");
        set.Remove(sale.UId, RemoveReason.Sold);
        var late = Sale(seller: SellerB);
        await Run(hinter.Process([late])); // never seen is still decided without a set entry
        Assert.That(sender.Sellers, Is.EqualTo(new[] { SellerA, SellerB }));
    }

    [Test]
    public async Task NothingHintedBeforeTheSetIsReadyButSalesAreCounted()
    {
        var hinter = Hinter(ready: false);
        time.Advance(TimeSpan.FromMinutes(10));
        var ignored = Value(QuickSaleHinter.Ignored, "warmup");
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Ignored, "warmup"), Is.EqualTo(ignored + 1));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected));
    }

    [Test]
    public async Task NothingHintedDuringWarmupThenHintsAfterwards()
    {
        var hinter = Hinter(warmedUp: false);
        time.Advance(TimeSpan.FromSeconds(179));
        var ignored = Value(QuickSaleHinter.Ignored, "warmup");
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Ignored, "warmup"), Is.EqualTo(ignored + 1));
        time.Advance(TimeSpan.FromSeconds(1));
        FeedUpsert();
        await Run(hinter.Process([Sale(SellerB)]));
        Assert.That(sender.Sellers, Is.EqualTo(new[] { SellerB }));
    }

    [Test]
    public async Task SetWithoutFeedUpsertsIsStale()
    {
        var hinter = Hinter(feed: false);
        var ignored = Value(QuickSaleHinter.Ignored, "set_stale");
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Ignored, "set_stale"), Is.EqualTo(ignored + 1));
    }

    [Test]
    public async Task ExpiringAuctionsDoesNotKeepTheSetHealthyAndAFreshFeedUpsertDoes()
    {
        var hinter = Hinter();
        time.Advance(TimeSpan.FromMinutes(3));
        set.ExpireEnded(DateTime.UtcNow.AddDays(10)); // touches LastChange like the periodic expiry
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty, "no feed upsert for three minutes");
        FeedUpsert();
        await Run(hinter.Process([Sale(SellerB)]));
        Assert.That(sender.Sellers, Is.EqualTo(new[] { SellerB }));
    }

    [TestCase("reconcile")]
    [TestCase("import")]
    public async Task UpsertsFromOtherSourcesDoNotCountAsFeed(string source)
    {
        var hinter = Hinter(feed: false);
        var listing = new SaveAuction
        {
            UId = 5, Uuid = "f", Tag = "TAG", AuctioneerId = SellerB, Start = DateTime.UtcNow, End = DateTime.UtcNow.AddHours(1),
            Bids = new(), Enchantments = new(), Context = new()
        };
        Assert.That(set.Upsert(listing, source), Is.True);
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task SecondHintForSameSellerWithinTheIntervalIsSuppressed()
    {
        var hinter = Hinter();
        var suppressed = Suppressed("seller_limit");
        await Run(hinter.Process([Sale(), Sale()]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(1));
        Assert.That(Suppressed("seller_limit"), Is.EqualTo(suppressed + 1));
        await Run(hinter.Process([Sale(SellerB)]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(2));
    }

    [TestCase(null, 900)]
    [TestCase("40", 40)]
    public async Task SellerIsHintedAgainAfterTheInterval(string configuredInterval, int interval)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["QUICK_SALE_HINT:ENABLED"] = "true",
            ["QUICK_SALE_HINT:SELLER_INTERVAL_SECONDS"] = configuredInterval,
        }).Build();
        options = QuickSaleOptions.FromConfig(config);
        var hinter = Hinter();
        await Run(hinter.Process([Sale()]));
        time.Advance(TimeSpan.FromSeconds(interval - 1));
        FeedUpsert();
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(1));
        time.Advance(TimeSpan.FromSeconds(1));
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task SellerMapIsPruned()
    {
        var hinter = Hinter();
        await Run(hinter.Process([Sale(), Sale(SellerB)]));
        Assert.That(hinter.TrackedSellers, Is.EqualTo(2));
        time.Advance(TimeSpan.FromSeconds(options.SellerIntervalSeconds));
        hinter.Process([]);
        Assert.That(hinter.TrackedSellers, Is.Zero);
    }

    private static string Seller(int i) => "a" + i.ToString("x31");

    [Test]
    public async Task DefaultGlobalCapLimitsHintsPerMinuteButDetectionStillCounts()
    {
        var hinter = Hinter();
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        var global = Suppressed("global_limit");
        await Run(hinter.Process(Enumerable.Range(1, 7).Select(i => Sale(Seller(i)))));
        Assert.That(sender.Sellers, Has.Count.EqualTo(5));
        Assert.That(Suppressed("global_limit"), Is.EqualTo(global + 2));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected + 7));
        Assert.That(hinter.TrackedSellers, Is.EqualTo(5), "a refused hint does not start the seller interval");
    }

    [Test]
    public async Task GlobalCapSlidesWithTheMinute()
    {
        options = options with { MaxHintsPerMinute = 2 };
        var hinter = Hinter();
        await Run(hinter.Process([Sale(Seller(1))]));
        time.Advance(TimeSpan.FromSeconds(30));
        await Run(hinter.Process([Sale(Seller(2)), Sale(Seller(3))]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(2));
        time.Advance(TimeSpan.FromSeconds(30));
        FeedUpsert();
        await Run(hinter.Process([Sale(Seller(4)), Sale(Seller(5))]));
        Assert.That(sender.Sellers, Has.Count.EqualTo(3), "only the first hint left the window");
    }

    [TestCase(RemoveReason.Summary)]
    [TestCase(RemoveReason.Manual)]
    [TestCase(RemoveReason.Cancelled)]
    [TestCase(RemoveReason.Ended)]
    public async Task AuctionRemovedFiveMinutesBeforeItsSaleIsNotNeverActive(RemoveReason reason)
    {
        var hinter = Hinter();
        var sale = Sale(endOffsetSeconds: -5);
        AddActive(sale, 300);
        set.Remove(sale.UId, reason);
        time.Advance(TimeSpan.FromMinutes(5));
        sale.End = time.Utc.AddSeconds(-5);
        FeedUpsert();
        await Run(hinter.Process([sale]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [TestCase(RemoveReason.Sold)]
    [TestCase(RemoveReason.Expired)]
    public void SaleAndExpiryRemovalsAreNotRemembered(RemoveReason reason)
    {
        var hinter = Hinter();
        var sale = Sale();
        AddActive(sale, 300);
        set.Remove(sale.UId, reason);
        Assert.That(hinter.TrackedRemovals, Is.Zero);
    }

    [Test]
    public void RemovalMemoryIsPrunedByTheRemovalHandlerWithoutAnyBatch()
    {
        var hinter = Hinter();
        var first = Sale();
        AddActive(first, 300);
        set.Remove(first.UId, RemoveReason.Summary);
        Assert.That(hinter.TrackedRemovals, Is.EqualTo(1));
        time.Advance(TimeSpan.FromMinutes(11));
        var second = Sale();
        AddActive(second, 300);
        set.Remove(second.UId, RemoveReason.Summary);
        Assert.That(hinter.TrackedRemovals, Is.EqualTo(1));
    }

    [Test]
    public async Task SaleCarryingItsStartIsClassifiedByItEvenWhenNotInTheSet()
    {
        var hinter = Hinter();
        var quick = Sale(SellerA);
        quick.Start = quick.End.AddSeconds(-25);
        var slow = Sale(SellerB);
        slow.Start = slow.End.AddSeconds(-26);
        await Run(hinter.Process([quick, slow]));
        Assert.That(sender.Sellers, Is.EqualTo(new[] { SellerA }));
    }

    [Test]
    public async Task AnonymisedSellerIsNotHinted()
    {
        var hinter = Hinter();
        await Run(hinter.Process([Sale(PlayerOptOut.AnonymousUuidPrefix + "A7")]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task OptedOutSellerIsNotHintedEvenBeforeMasking()
    {
        var hinter = Hinter();
        await Run(hinter.Process([Sale(PlayerOptOut.LegacyPlayerUuids[0])]));
        Assert.That(sender.Sellers, Is.Empty);
    }

    [Test]
    public async Task DisabledFlagCountsDetectionButDoesNotPost()
    {
        options = new QuickSaleOptions { Enabled = false };
        var hinter = Hinter();
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        var sent = Value(QuickSaleHinter.HintsSent);
        await Run(hinter.Process([Sale()]));
        Assert.That(sender.Sellers, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected + 1));
        Assert.That(Value(QuickSaleHinter.HintsSent), Is.EqualTo(sent));
    }

    [Test]
    public async Task ConfiguredProxyDoesNotEnableDeliveryByDefault()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["PROXY_BASE_URL"] = "https://proxy.invalid",
        }).Build();
        var hinter = Hinter(config: config);
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        var sent = Value(QuickSaleHinter.HintsSent);
        var posts = hinter.Process([Sale()]);
        await Run(posts);
        Assert.That(posts, Is.Empty);
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected + 1));
        Assert.That(Value(QuickSaleHinter.HintsSent), Is.EqualTo(sent));
    }

    [Test]
    public void MissingProxyAddressDisablesTheHintOnceWithoutThrowing()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["QUICK_SALE_HINT:ENABLED"] = "true",
        }).Build();
        var hinter = Hinter(config: config);
        var detected = Value(QuickSaleHinter.Detected, "never_active");
        var sent = Value(QuickSaleHinter.HintsSent);
        Assert.DoesNotThrow(() => hinter.Observe([Sale()]));
        Assert.That(logger.Infos, Is.EqualTo(1));
        Assert.That(Value(QuickSaleHinter.Detected, "never_active"), Is.EqualTo(detected + 1));
        Assert.That(Value(QuickSaleHinter.HintsSent), Is.EqualTo(sent));
    }

    [Test]
    public async Task FailingPostIsSwallowedAndWarnedAboutOnce()
    {
        sender.Behaviour = _ => throw new InvalidOperationException("down");
        var hinter = Hinter();
        var failed = Value(QuickSaleHinter.HintsFailed);
        IReadOnlyList<Task> posts = null;
        Assert.DoesNotThrow(() => posts = hinter.Process([Sale("cccccccccccccccccccccccccccccccc"), Sale(SellerA), Sale(SellerB)]));
        await Run(posts);
        Assert.That(Value(QuickSaleHinter.HintsFailed), Is.EqualTo(failed + 3));
        Assert.That(logger.Warnings, Is.EqualTo(1));
        time.Advance(TimeSpan.FromSeconds(options.SellerIntervalSeconds));
        FeedUpsert();
        await Run(hinter.Process([Sale()]));
        Assert.That(logger.Warnings, Is.EqualTo(2));
    }

    [Test]
    public async Task FailingAsyncPostDoesNotThrowToTheCaller()
    {
        sender.Behaviour = async _ => { await Task.Yield(); throw new TimeoutException(); };
        var hinter = Hinter();
        var sent = Value(QuickSaleHinter.HintsSent);
        var failed = Value(QuickSaleHinter.HintsFailed);
        IReadOnlyList<Task> posts = null;
        Assert.DoesNotThrow(() => posts = hinter.Process([Sale()]));
        await Run(posts);
        Assert.That(sender.Sellers, Has.Count.EqualTo(1));
        Assert.That(Value(QuickSaleHinter.HintsSent), Is.EqualTo(sent));
        Assert.That(Value(QuickSaleHinter.HintsFailed), Is.EqualTo(failed + 1));
    }

    [Test]
    public async Task SlowPostDoesNotBlockTheCallerAndCountsOnlyOnSuccess()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource();
        sender.Behaviour = _ =>
        {
            started.SetResult();
            return release.Task;
        };
        var hinter = Hinter();
        var sent = Value(QuickSaleHinter.HintsSent);
        var post = hinter.Process([Sale()]).Single();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(post.IsCompleted, Is.False);
        var sentBeforeRelease = Value(QuickSaleHinter.HintsSent);
        release.SetResult();
        await post;
        Assert.That(sentBeforeRelease, Is.EqualTo(sent));
        Assert.That(Value(QuickSaleHinter.HintsSent), Is.EqualTo(sent + 1));
    }

    [Test]
    public async Task ObservingDoesNotChangeBatchOrSet()
    {
        var hinter = Hinter();
        var sold = Sale();
        AddActive(sold, 10);
        var other = new SaveAuction { UId = 7, Uuid = "x", AuctioneerId = SellerB, Start = DateTime.UtcNow, End = DateTime.UtcNow.AddHours(1), Tag = "T", Bids = new(), Enchantments = new(), Context = new() };
        set.Upsert(other, "test");
        var batch = new List<SaveAuction> { sold, other };
        var version = set.Version;
        var count = set.Count;
        var snapshot = batch.Select(a => (a.UId, a.AuctioneerId, a.End, a.Start, a.HighestBidAmount)).ToList();

        await Run(hinter.Process(batch));
        hinter.Observe(batch);

        Assert.That(set.Version, Is.EqualTo(version));
        Assert.That(set.Count, Is.EqualTo(count));
        Assert.That(set.TryGet(sold.UId, out _), Is.True);
        Assert.That(batch.Select(a => (a.UId, a.AuctioneerId, a.End, a.Start, a.HighestBidAmount)), Is.EqualTo(snapshot));
    }

    [Test]
    public void NullBatchIsIgnored()
        => Assert.DoesNotThrow(() => Hinter().Observe(null));
}
