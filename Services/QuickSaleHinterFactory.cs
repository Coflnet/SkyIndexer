using System;
using Coflnet.Sky.Core;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Indexer;

public static class QuickSaleHinterFactory
{
    public static QuickSaleHinter Create(IServiceProvider services)
        => Create(services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ActiveAuctionSetService>().Set,
            services.GetRequiredService<ILogger<QuickSaleHinter>>());

    /// <summary>
    /// Without a proxy address, log once at startup and keep counting detections.
    /// </summary>
    public static QuickSaleHinter Create(IConfiguration config, ActiveAuctionSet set, ILogger logger, TimeProvider time = null)
    {
        var options = QuickSaleOptions.FromConfig(config, logger);
        var url = config["PROXY_BASE_URL"];
        if (string.IsNullOrWhiteSpace(url))
        {
            logger?.LogInformation("PROXY_BASE_URL is not configured, quick sale hints are disabled");
            return new QuickSaleHinter(set, null, options, time, logger);
        }
        return new QuickSaleHinter(set, new ProxyQuickSaleHintSender(new BaseApi(url)), options, time, logger);
    }
}
