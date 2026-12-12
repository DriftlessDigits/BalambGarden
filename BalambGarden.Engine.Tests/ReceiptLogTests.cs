using BalambGarden.Engine.Census;
using BalambGarden.Engine.Sync;
using Xunit;

namespace BalambGarden.Engine.Tests;

public class ReceiptLogTests
{
    private static readonly EstateKey Garden = new(340, 11, 32);
    private static readonly DateTimeOffset T0 = new(2026, 8, 23, 6, 0, 0, TimeSpan.Zero);

    /// <summary>A log with the id-space already open - the ordinary starting state, since
    /// Append refuses to run before an era exists.</summary>
    private static ReceiptLog Live(string era = "q7f3nx")
    {
        var log = new ReceiptLog();
        log.MintEra(era);
        return log;
    }

    private static LoggedReceipt Bed(
        ReceiptLog log, SyncKind kind, DateTimeOffset at,
        int patchOrdinal = 0, int bedSlot = 3, EstateKey? estate = null)
        => log.Append(kind, SyncSource.Chain, at, estate ?? Garden, isPot: false,
            patchOrdinal: patchOrdinal, bedSlot: bedSlot, patchId: 0x3312, potKey: -1);

    private static LoggedReceipt Pot(
        ReceiptLog log, SyncKind kind, DateTimeOffset at, int potKey = 3)
        => log.Append(kind, SyncSource.Chain, at, Garden, isPot: true,
            patchOrdinal: 0, bedSlot: 0, patchId: 0, potKey: potKey);

    /// <summary>Ruled 2026-08-29 (piece 2, option A): the raw HouseId is banked on the entry
    /// at act time, because the wire canonical (`bed|houseId|...`) needs the game's own 8
    /// bytes and EstateKey is a lossy decomposition that cannot give them back.</summary>
    [Fact]
    public void Append_banks_the_house_id_on_the_entry()
    {
        var log = Live();
        var entry = log.Append(SyncKind.Tend, SyncSource.Chain, T0, Garden, isPot: false,
            patchOrdinal: 0, bedSlot: 3, patchId: 0x3312, potKey: -1,
            houseId: 0x0037015401CB0039UL);
        Assert.Equal(0x0037015401CB0039UL, entry.HouseId);
    }

    [Fact]
    public void House_id_survives_the_json_round_trip()
    {
        var log = Live();
        log.Append(SyncKind.Tend, SyncSource.Chain, T0, Garden, isPot: false,
            patchOrdinal: 0, bedSlot: 3, patchId: 0x3312, potKey: -1,
            houseId: 0x0037015401CB0039UL);
        var back = ReceiptLog.FromJson(log.ToJson());
        Assert.Equal(0x0037015401CB0039UL, back.Entries[0].HouseId);
    }

    /// <summary>A pre-upgrade log has no houseId on its entries; they load as the honest 0
    /// (unsendable - the send guard's job), never as an invented value.</summary>
    [Fact]
    public void Legacy_entries_without_the_field_load_as_zero()
    {
        var log = Live();
        log.Append(SyncKind.Tend, SyncSource.Chain, T0, Garden, isPot: false,
            patchOrdinal: 0, bedSlot: 3, patchId: 0x3312, potKey: -1,
            houseId: 0x0037015401CB0039UL);
        var json = log.ToJson();
        var token = $",\r\n      \"houseId\": {0x0037015401CB0039UL}";
        Assert.Contains(token, json);   // guards the surgery below against format drift
        var back = ReceiptLog.FromJson(json.Replace(token, ""));
        Assert.Equal(0UL, back.Entries[0].HouseId);
    }

    [Fact]
    public void Append_assigns_monotonic_seq_from_one()
    {
        var log = Live();
        Assert.Equal(1, Bed(log, SyncKind.Tend, T0).Seq);
        Assert.Equal(2, Bed(log, SyncKind.Fertilize, T0).Seq);
        Assert.Equal(3, Pot(log, SyncKind.PotWater, T0).Seq);
        Assert.Equal(3, log.Counter);
        Assert.Equal(3, log.Entries.Count);
    }

    [Fact]
    public void Append_returns_the_entry_it_stored()
    {
        var log = Live();
        var entry = log.Append(SyncKind.Plant, SyncSource.Chat, T0, Garden, isPot: false,
            patchOrdinal: 1, bedSlot: 2, patchId: 0x3312, potKey: -1,
            data: new SyncData(Species: 50, Soil: 7031));
        Assert.Same(entry, log.Entries[0]);
        Assert.Equal((ushort)50, entry.Data.Species);
    }

    [Fact]
    public void Append_before_any_era_throws()
    {
        var log = new ReceiptLog();
        Assert.Equal("", log.Era);
        Assert.Throws<InvalidOperationException>(() => Bed(log, SyncKind.Tend, T0));
        Assert.Empty(log.Entries);
        Assert.Equal(0, log.Counter);
    }

    [Fact]
    public void Entries_stamp_the_era_they_were_born_under()
    {
        var log = Live("aaaaaa");
        Bed(log, SyncKind.Plant, T0);
        Bed(log, SyncKind.Tend, T0.AddHours(1));

        log.MintEra("bbbbbb");
        Bed(log, SyncKind.Fertilize, T0.AddHours(2));

        Assert.Equal(["aaaaaa", "aaaaaa", "bbbbbb"], log.Entries.Select(e => e.Era));
    }

    [Fact]
    public void Populated_log_round_trips()
    {
        var log = Live("k7f3qw");
        Bed(log, SyncKind.Tend, T0.AddHours(-1));
        log.MarkSent(1);
        Bed(log, SyncKind.Plant, T0);
        log.Append(SyncKind.Harvest, SyncSource.Chat, T0.AddHours(2), Garden, isPot: false,
            patchOrdinal: 0, bedSlot: 3, patchId: 0x3312, potKey: -1,
            data: new SyncData(Yields: [new SyncYield(4842, 2)]));
        Pot(log, SyncKind.Fertilize, T0.AddHours(3));

        var back = ReceiptLog.FromJson(log.ToJson());

        Assert.Equal("k7f3qw", back.Era);
        Assert.Equal(4, back.Counter);
        Assert.Equal(1, back.LastSentSeq);
        // Record equality on SyncData compares Yields by reference, so the whole-log
        // comparison rides the serialized form; the entries themselves are checked field-wise.
        Assert.Equal(log.ToJson(), back.ToJson());
        Assert.Equal(3, back.Entries.Count);
        Assert.All(back.Entries, e => Assert.Equal("k7f3qw", e.Era));
        Assert.Equal(log.Entries[0], back.Entries[0]);
        Assert.Equal(log.Entries[2], back.Entries[2]);
        Assert.Equal(SyncKind.Harvest, back.Entries[1].Kind);
        Assert.Equal(SyncSource.Chat, back.Entries[1].Source);
        Assert.Equal(4842u, back.Entries[1].Data.Yields![0].Item);
        Assert.Equal(2, back.Entries[1].Data.Yields![0].Qty);
        Assert.Equal(T0.AddHours(3), back.Entries[2].At);
        Assert.Equal(Garden, back.Entries[2].Estate);
    }

    [Fact]
    public void Empty_log_round_trips()
    {
        var back = ReceiptLog.FromJson(new ReceiptLog().ToJson());
        Assert.Empty(back.Entries);
        Assert.Equal("", back.Era);
        Assert.Equal(0, back.Counter);
        Assert.Equal(0, back.LastSentSeq);
    }

    [Fact]
    public void A_fresh_log_is_entirely_unsent()
    {
        var log = Live();
        Bed(log, SyncKind.Tend, T0);
        Bed(log, SyncKind.Tend, T0.AddHours(1));
        Assert.Equal([1L, 2L], log.Unsent().Select(e => e.Seq));
    }

    [Fact]
    public void Marking_sent_shrinks_the_outbox()
    {
        var log = Live();
        for (var i = 0; i < 4; i++)
            Bed(log, SyncKind.Tend, T0.AddHours(i));

        log.MarkSent(2);
        Assert.Equal([3L, 4L], log.Unsent().Select(e => e.Seq));

        log.MarkSent(4);
        Assert.Empty(log.Unsent());

        Bed(log, SyncKind.Fertilize, T0.AddHours(9));
        Assert.Equal([5L], log.Unsent().Select(e => e.Seq));
    }

    [Fact]
    public void Marking_sent_lower_is_ignored()
    {
        var log = Live();
        for (var i = 0; i < 3; i++)
            Bed(log, SyncKind.Tend, T0.AddHours(i));

        log.MarkSent(3);
        log.MarkSent(1);
        Assert.Equal(3, log.LastSentSeq);
        Assert.Empty(log.Unsent());
    }

    [Fact]
    public void Minting_opens_a_fresh_id_space_and_resets_counter_and_high_water_mark()
    {
        var log = Live("oldera");
        Bed(log, SyncKind.Fertilize, T0);
        Bed(log, SyncKind.Tend, T0.AddHours(1));
        log.MarkSent(2);

        log.MintEra("k7f3qw");

        Assert.Equal("k7f3qw", log.Era);
        Assert.Equal(0, log.Counter);
        Assert.Equal(0, log.LastSentSeq);
        Assert.Empty(log.Entries);
        Assert.Equal(1, Bed(log, SyncKind.Tend, T0.AddHours(2)).Seq);
    }

    [Fact]
    public void Old_era_entries_never_reappear_in_the_outbox()
    {
        var log = Live("oldera");
        Bed(log, SyncKind.Plant, T0);
        Bed(log, SyncKind.Tend, T0.AddHours(1));
        Bed(log, SyncKind.Fertilize, T0.AddHours(2));
        log.MarkSent(1); // Two old-era entries still look unsent by Seq alone.

        log.MintEra("newera");

        // LastSentSeq is zeroed and the old Seqs are all above it - era scoping is the only
        // thing keeping them out, which is the point.
        Assert.Equal(0, log.LastSentSeq);
        Assert.Empty(log.Unsent());

        Bed(log, SyncKind.Tend, T0.AddHours(3));
        Bed(log, SyncKind.Tend, T0.AddHours(4));
        Assert.Equal([SyncKind.Tend, SyncKind.Tend], log.Unsent().Select(e => e.Kind));
        Assert.Equal([1L, 2L], log.Unsent().Select(e => e.Seq));
        Assert.All(log.Unsent(), e => Assert.Equal("newera", e.Era));

        log.MarkSent(1);
        Assert.Equal([2L], log.Unsent().Select(e => e.Seq));
    }

    [Fact]
    public void Marking_sent_prunes_acknowledged_entries_and_keeps_counter_and_unsent_tail()
    {
        var log = Live("e1");
        for (var i = 0; i < 5; i++)
            Bed(log, SyncKind.Tend, T0.AddHours(i));
        Assert.Equal(5, log.Counter);
        Assert.Equal(0, log.LastSentSeq);

        log.MarkSent(3);

        Assert.Equal("e1", log.Era);
        Assert.Equal(5, log.Counter);
        Assert.Equal(3, log.LastSentSeq);
        Assert.Equal([4L, 5L], log.Entries.Select(e => e.Seq));
        Assert.Equal([4L, 5L], log.Unsent().Select(e => e.Seq));

        var next = Bed(log, SyncKind.Tend, T0.AddHours(5));
        Assert.Equal(6, next.Seq);
        Assert.Equal(6, log.Counter);
    }

    [Fact]
    public void Marking_sent_prunes_retired_older_eras_alongside_current_era()
    {
        var log = Live("e0");
        Bed(log, SyncKind.Plant, T0);
        Bed(log, SyncKind.Tend, T0.AddHours(1));
        log.MintEra("e1");
        Bed(log, SyncKind.Tend, T0.AddHours(2));
        Bed(log, SyncKind.Fertilize, T0.AddHours(3));

        log.MarkSent(1);

        Assert.Equal("e1", log.Era);
        Assert.Equal(2, log.Counter);
        Assert.Equal(1, log.LastSentSeq);
        var survivor = Assert.Single(log.Entries);
        Assert.Equal("e1", survivor.Era);
        Assert.Equal(2, survivor.Seq);
    }

    [Fact]
    public void Loading_pre_prune_log_prunes_retired_and_acknowledged_entries_and_preserves_metadata()
    {
        // Build a pre-prune JSON holding 50 old-era entries + 10 current-era entries with LastSentSeq = 10.
        var entries = new List<LoggedReceipt>();
        for (var i = 1; i <= 50; i++)
        {
            entries.Add(new LoggedReceipt(
                Seq: i, Era: "e0", Kind: SyncKind.Tend, Source: SyncSource.Chain,
                At: T0.AddMinutes(i), Estate: Garden, IsPot: false,
                PatchOrdinal: 0, BedSlot: 3, PatchId: 0x3312, PotKey: -1,
                Data: SyncData.Empty, HouseId: 0x0037015401CB0039UL));
        }
        for (var i = 1; i <= 10; i++)
        {
            entries.Add(new LoggedReceipt(
                Seq: i, Era: "e1", Kind: SyncKind.Tend, Source: SyncSource.Chain,
                At: T0.AddHours(i), Estate: Garden, IsPot: false,
                PatchOrdinal: 0, BedSlot: 3, PatchId: 0x3312, PotKey: -1,
                Data: SyncData.Empty, HouseId: 0x0037015401CB0039UL));
        }
        var prePrune = new ReceiptLog
        {
            Version = 2,
            Era = "e1",
            Counter = 10,
            LastSentSeq = 10,
            Entries = entries,
        };
        var prePruneJson = prePrune.ToJson();

        var loaded = ReceiptLog.FromJson(prePruneJson);

        Assert.Equal(2, loaded.Version);
        Assert.Equal("e1", loaded.Era);
        Assert.Equal(10, loaded.Counter);
        Assert.Equal(10, loaded.LastSentSeq);
        Assert.Empty(loaded.Entries);
        Assert.Empty(loaded.Unsent());
        Assert.True(loaded.ToJson().Length < prePruneJson.Length / 10);

        var next = Bed(loaded, SyncKind.Tend, T0.AddHours(11));
        Assert.Equal(11, next.Seq);
    }

    [Fact]
    public void Loading_pre_prune_log_with_partial_ack_retains_unsent_current_era_entries()
    {
        var entries = new List<LoggedReceipt>();
        for (var i = 1; i <= 5; i++)
        {
            entries.Add(new LoggedReceipt(
                Seq: i, Era: "e0", Kind: SyncKind.Plant, Source: SyncSource.Chat,
                At: T0.AddMinutes(i), Estate: Garden, IsPot: false,
                PatchOrdinal: 0, BedSlot: 3, PatchId: 0x3312, PotKey: -1,
                Data: SyncData.Empty));
        }
        for (var i = 1; i <= 5; i++)
        {
            entries.Add(new LoggedReceipt(
                Seq: i, Era: "e1", Kind: SyncKind.Tend, Source: SyncSource.Chain,
                At: T0.AddHours(i), Estate: Garden, IsPot: false,
                PatchOrdinal: 0, BedSlot: 3, PatchId: 0x3312, PotKey: -1,
                Data: SyncData.Empty));
        }
        var prePrune = new ReceiptLog
        {
            Version = 2,
            Era = "e1",
            Counter = 5,
            LastSentSeq = 3,
            Entries = entries,
        };

        var loaded = ReceiptLog.FromJson(prePrune.ToJson());

        Assert.Equal("e1", loaded.Era);
        Assert.Equal(5, loaded.Counter);
        Assert.Equal(3, loaded.LastSentSeq);
        Assert.Equal([4L, 5L], loaded.Entries.Select(e => e.Seq));
        Assert.Equal([4L, 5L], loaded.Unsent().Select(e => e.Seq));
    }
}

public class MintEraBoundaryTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a:b")]
    public void MintEra_rejects_unmintable_slugs(string bad)
    {
        var log = new ReceiptLog();
        Assert.Throws<ArgumentException>(() => log.MintEra(bad));
    }
}
