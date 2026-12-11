using System.Collections.Concurrent;
using Coflnet.Kafka;
using Coflnet.Sky.Core;
using Coflnet.Sky.Core.Archive;
using Coflnet.Sky.Indexer.Archive;
using Coflnet.Sky.Indexer.Controllers;
using Coflnet.Sky.Indexer.Infrastructure;
using Coflnet.Sky.Items.Client.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Prometheus;
using StackExchange.Redis;

namespace Coflnet.Sky.Indexer
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {

            services.AddControllers();
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "SkyIndexer", Version = "v1" });
            });
            services.AddJaeger(Configuration);

            services.AddDbContext<HypixelContext>();
            // loaded before the other hosted services start and refreshed hourly
            services.AddPlayerOptOut();
            services.AddSingleton<ActiveAhStateService>();
            services.AddSingleton<ItemDetails>();
            services.AddSingleton<ItemPrices>();
            services.AddSingleton<NBT>();
            services.AddSingleton<ActiveAuctionDbLoader>(di => new ActiveAuctionDbLoader(null, di.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ActiveAuctionSetService>>()));
            services.AddSingleton<ActiveAuctionSetService>();
            services.AddHostedService<ActiveAuctionSetService>(a => a.GetRequiredService<ActiveAuctionSetService>());
            services.AddSingleton<IItemsApi>(di=>
            {
                var config = di.GetRequiredService<IConfiguration>();
                return new ItemsApi(config["ITEMS_BASE_URL"]);
            });
            // used to clean up the data of a user in the other services when the account is deleted
            services.AddSingleton<Settings.Client.Api.ISettingsApi>(di =>
                new Settings.Client.Api.SettingsApi(di.GetRequiredService<IConfiguration>()["SETTINGS_BASE_URL"]));
            services.AddSingleton<McConnect.Api.IConnectApi>(di =>
                new McConnect.Api.ConnectApi(di.GetRequiredService<IConfiguration>()["MCCONNECT_BASE_URL"]));
            services.AddSingleton<PlayerState.Client.Api.IPlayerStateApi>(di =>
                new PlayerState.Client.Api.PlayerStateApi(di.GetRequiredService<IConfiguration>()["PLAYERSTATE_BASE_URL"]));
            services.AddHostedService<ActiveAhStateService>(a => a.GetRequiredService<ActiveAhStateService>());

            var redisOptions = ConfigurationOptions.Parse(Configuration["REDIS_HOST"]);
            services.AddSingleton<IConnectionMultiplexer>(provider => ConnectionMultiplexer.Connect(redisOptions));
            services.AddSingleton<NameUpdateService>();
            services.AddHostedService<Numberer>();
            services.AddSingleton<WhipedTracker>();
            services.AddSingleton<QuickSaleHinter>(QuickSaleHinterFactory.Create);
            services.AddSingleton<Indexer>();
            services.AddHostedService<Indexer>(di=>di.GetRequiredService<Indexer>());
            services.AddSingleton<ConcurrentQueue<AuctionResult>>();
            services.AddSingleton<Kafka.KafkaCreator>();

            // auction archive (README "Auction archive"): blob store always registered, background work only behind the flags
            ArchiveContext.SetConfiguration(Configuration);
            services.AddSingleton<S3AuctionBlobStore>();
            services.AddSingleton<IAuctionBlobStore>(p => p.GetRequiredService<S3AuctionBlobStore>());
            services.AddSingleton<IArchiveMetaStore>(p => p.GetRequiredService<S3AuctionBlobStore>());
            services.AddSingleton<IArchiveObjectProbe>(p => p.GetRequiredService<S3AuctionBlobStore>());
            var archiveEnabled = bool.TryParse(Configuration["ARCHIVE:ENABLED"], out var archive) && archive;
            var s3Enabled = bool.TryParse(Configuration["S3:ENABLED"], out var s3) && s3;
            services.AddSingleton<IArchiveItemCheckpoints, RedisArchiveItemCheckpoints>();
            if (archiveEnabled && s3Enabled)
            {
                services.AddHostedService<AuctionArchiveJob>();
                // indexes the Scylla months SkyAuctions hands over in R2 manifests (SkyAuctions may not write MariaDB)
                services.AddHostedService<ScyllaArchiveImportWorker>();
            }
            if (archiveEnabled)
                services.AddHostedService<AuctionRetentionWorker>();
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.UseDeveloperExceptionPage();
            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "SkyIndexer v1");
                c.RoutePrefix = "api";
            });

            app.UseRouting();

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMetrics();
                endpoints.MapControllers();
                endpoints.MapGet("/health/ready", async context =>
                {
                    try
                    {
                        await DatabaseReadiness.CheckAsync(context.RequestServices.GetRequiredService<HypixelContext>(), context.RequestAborted);
                        context.Response.StatusCode = 200;
                    }
                    catch (System.InvalidOperationException)
                    {
                        context.Response.StatusCode = 503;
                    }
                });
            });
        }
    }
}
