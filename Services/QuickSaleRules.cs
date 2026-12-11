using System;
using System.Linq;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Indexer;

public enum QuickSaleReason
{
    NeverActive,
    SoldQuickly
}

/// <summary>Settings of the quick sale detection, read from the <c>QUICK_SALE_HINT</c> config section.</summary>
public record QuickSaleOptions
{
    /// <summary>Enables outbound hints. Detection always runs.</summary>
    public bool Enabled { get; init; }
    public long MinPrice { get; init; } = 1_000_000;
    public int MaxListedSeconds { get; init; } = 25;
    public int MaxAgeSeconds { get; init; } = 180;
    public int WarmupSeconds { get; init; } = 180;

    /// <summary>How far the sale time may lie ahead of the local clock</summary>
    public int MaxFutureSeconds { get; init; } = 5;
    /// <summary>Minimum time between two hints for the same seller</summary>
    public int SellerIntervalSeconds { get; init; } = 900;

    public int MaxHintsPerMinute { get; init; } = 5;

    public static QuickSaleOptions FromConfig(IConfiguration config, ILogger logger = null)
    {
        var section = config?.GetSection("QUICK_SALE_HINT");
        var defaults = new QuickSaleOptions();
        return new QuickSaleOptions
        {
            Enabled = Read("ENABLED", defaults.Enabled, bool.TryParse, _ => true),
            MinPrice = Read("MIN_PRICE", defaults.MinPrice, long.TryParse, v => v is >= 1 and <= 100_000_000_000),
            MaxListedSeconds = Read("MAX_LISTED_SECONDS", defaults.MaxListedSeconds, int.TryParse, v => v is >= 1 and <= 600),
            MaxAgeSeconds = Read("MAX_AGE_SECONDS", defaults.MaxAgeSeconds, int.TryParse, v => v is >= 1 and <= 3600),
            MaxFutureSeconds = Read("MAX_FUTURE_SECONDS", defaults.MaxFutureSeconds, int.TryParse, v => v is >= 0 and <= 60),
            WarmupSeconds = Read("WARMUP_SECONDS", defaults.WarmupSeconds, int.TryParse, v => v is >= 0 and <= 3600),
            SellerIntervalSeconds = Read("SELLER_INTERVAL_SECONDS", defaults.SellerIntervalSeconds, int.TryParse, v => v is >= 1 and <= 86400),
            MaxHintsPerMinute = Read("MAX_HINTS_PER_MINUTE", defaults.MaxHintsPerMinute, int.TryParse, v => v is >= 1 and <= 1000),
        };

        T Read<T>(string key, T fallback, Parser<T> parse, Func<T, bool> inRange)
        {
            var text = section?[key];
            if (string.IsNullOrEmpty(text))
                return fallback;
            if (parse(text, out var value) && inRange(value))
                return value;
            logger?.LogWarning("QUICK_SALE_HINT:{key} value '{value}' is invalid or out of range, using {fallback}", key, text, fallback);
            return fallback;
        }
    }

    private delegate bool Parser<T>(string text, out T value);
}

/// <summary>Pure decision functions of the quick sale detection</summary>
public static class QuickSaleRules
{
    /// <summary>
    /// Checks the sale price, seller and age of a BIN sale, allowing for clock skew.
    /// </summary>
    public static bool IsCandidate(SaveAuction sale, DateTime now, QuickSaleOptions options)
    {
        if (sale == null || !sale.Bin)
            return false;
        var price = Indexer.HighestKnownBid(sale);
        if (price <= 0 || price < options.MinPrice || !IsValidSellerId(sale.AuctioneerId))
            return false;
        var age = now - sale.End;
        return age <= TimeSpan.FromSeconds(options.MaxAgeSeconds) && age >= -TimeSpan.FromSeconds(options.MaxFutureSeconds);
    }

    /// <summary>
    /// Prefer the original listing time from the active set. A sale without either listing
    /// timestamp counts as never active only if the set has no record of it.
    /// </summary>
    public static QuickSaleReason? Classify(SaveAuction sale, SaveAuction knownActive, QuickSaleOptions options)
    {
        if (knownActive == null && sale.Start.Year <= 1)
            return QuickSaleReason.NeverActive;
        // the sale itself may carry the listing time (sales found by a player check)
        var listed = sale.End - (knownActive?.Start ?? sale.Start);
        if (listed < TimeSpan.Zero || listed > TimeSpan.FromSeconds(options.MaxListedSeconds))
            return null;
        return QuickSaleReason.SoldQuickly;
    }

    public static bool IsValidSellerId(string id)
        => id is { Length: 32 } && id.All(Uri.IsHexDigit)
            && !PlayerOptOut.IsAnonymousUuid(id) && !PlayerOptOut.IsOptedOut(id);

    public static string Label(QuickSaleReason reason)
        => reason == QuickSaleReason.NeverActive ? "never_active" : "sold_quickly";
}
