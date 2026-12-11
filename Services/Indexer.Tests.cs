using NUnit.Framework;
using Coflnet.Sky.Core;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Coflnet.Sky.Indexer;
public class IndexerTests
{
    [Test]
    public void Test1()
    {
        var activeAuction = new SaveAuction() {HighestBidAmount = 100};
        var dbAuction = new SaveAuction();
        Indexer.UpdateHighestBid(activeAuction, dbAuction);
        Assert.That(dbAuction.HighestBidAmount, Is.EqualTo(100));
    }
    [Test]
    public void GetFromBid()
    {
        var activeAuction = new SaveAuction() {Bids = new () {new SaveBids() {Amount = 100}}};
        var dbAuction = new SaveAuction();
        Indexer.UpdateHighestBid(activeAuction, dbAuction);
        Assert.That(dbAuction.HighestBidAmount, Is.EqualTo(100));
    }

    [Test]
    public async Task NumberingAnAuctionOnlyWritesTheSellerIdWhenTheItemIsAlreadyNumbered()
    {
        using var db = new HypixelContext();
        var auction = new SaveAuction { Id = 1, ItemId = 2, AuctioneerId = "seller", HighestBidAmount = 0 };
        var entry = db.Attach(auction);

        // A sale can commit after this worker reads the auction. Check exactly what it would write.
        await new Numberer().NumberAuction(db, auction, new Dictionary<string, int> { ["seller"] = 42 });
        db.ChangeTracker.DetectChanges();

        Assert.That(auction.SellerId, Is.EqualTo(42));
        Assert.That(entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name),
            Is.EquivalentTo(new[] { nameof(SaveAuction.SellerId) }));
    }

    [Test]
    public void EmptyUpdateRepairsHighestBidFromStoredBids()
    {
        var stored = new SaveAuction { Bids = [new SaveBids { Amount = 62_000_000 }] };

        Indexer.UpdateHighestBid(new SaveAuction { Bids = [] }, stored);

        Assert.That(stored.HighestBidAmount, Is.EqualTo(62_000_000));
    }

    [TestCase(120, 100, 120)]
    [TestCase(80, 100, 100)]
    public void PartialBidListPreservesHighestReportedAmount(long incomingAmount, long storedAmount, long expected)
    {
        var incoming = new SaveAuction { HighestBidAmount = incomingAmount, Bids = [new SaveBids { Amount = 50 }] };
        var stored = new SaveAuction { HighestBidAmount = storedAmount };

        Indexer.UpdateHighestBid(incoming, stored);

        Assert.That(stored.HighestBidAmount, Is.EqualTo(expected));
    }

    [Test]
    public void DeduplicateNbtLookupsKeepsFirstValuePerKey()
    {
        var deduplicated = Indexer.DeduplicateNbtLookups(new[]
        {
            new NBTLookup(229, 1),
            new NBTLookup(229, 2),
            new NBTLookup(42, 3),
            new NBTLookup(42, 4)
        });

        Assert.That(deduplicated, Has.Length.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(deduplicated[0].KeyId, Is.EqualTo(229));
            Assert.That(deduplicated[0].Value, Is.EqualTo(1));
            Assert.That(deduplicated[1].KeyId, Is.EqualTo(42));
            Assert.That(deduplicated[1].Value, Is.EqualTo(3));
        });
    }

    [TestCase("Ekwav", "Ekwav")]
    [TestCase("abc_123", "abc_123")]
    [TestCase("abcdefghijklmnop", "abcdefghijklmnop")]
    [TestCase("  Ekwav\r\n", "Ekwav")]
    [TestCase("", null)]
    [TestCase("abcdefghijklmnopq", null)]
    [TestCase("rate limit exceeded", null)]
    [TestCase("{\"error\":\"blocked\"}", null)]
    [TestCase("invalid-name", null)]
    [TestCase("Ekwav!", null)]
    [TestCase(null, null)]
    public void NormalizeMinecraftUsernameRejectsInvalidProviderResponses(string response, string expected)
    {
        Assert.That(Coflnet.Sky.Core.Program.NormalizeMinecraftUsername(response), Is.EqualTo(expected));
    }

    [Test]
    public void ProtectedPlayerIsRemovedFromIncomingAuctionData()
    {
        var protectedPlayer = PermanentAnonymization.PlayerUuids[0];
        var auction = new SaveAuction
        {
            AuctioneerId = protectedPlayer,
            SellerId = 42,
            Bids = [new SaveBids { Bidder = protectedPlayer, BidderId = 42 }]
        };

        PermanentAnonymization.Apply(auction);

        Assert.Multiple(() =>
        {
            Assert.That(auction.AuctioneerId, Is.Not.EqualTo(protectedPlayer));
            Assert.That(auction.AuctioneerId, Has.Length.EqualTo(32));
            Assert.That(auction.SellerId, Is.Zero);
            Assert.That(auction.Bids[0].Bidder, Is.Not.EqualTo(protectedPlayer));
            Assert.That(auction.Bids[0].Bidder, Has.Length.EqualTo(32));
            Assert.That(auction.Bids[0].BidderId, Is.Zero);
        });
    }

    [TestCase("f3c19fb53ea940f3921e90faab8e2b30")]
    [TestCase("F3C19FB5-3EA9-40F3-921E-90FAAB8E2B30")]
    [TestCase("69100d30114a474c82bcb3bc8fd6c9ac")]
    public void ProtectedPlayerUuidMatchingIsFormatIndependent(string uuid)
    {
        Assert.That(PermanentAnonymization.IsProtectedPlayer(uuid), Is.True);
    }
}
