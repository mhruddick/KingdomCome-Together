// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Text;

namespace KcdMp.Client.Tests;

public class BooksAndRecipesSaveTests
{
    private static byte[] Tlv(ushort tag, byte[] payload)
    {
        var b = new byte[6 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(b, tag);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), (uint)payload.Length);
        payload.CopyTo(b, 6);
        return b;
    }

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] G(string guid) => new Guid(guid).ToByteArray();

    private const string Henry = WhsSave.HenrySoul;
    private const string Shared = "11111111-2222-3333-4444-555555555555";
    private const string Groschen = "5ef63059-322e-4e1b-abe8-926e100c770e";

    // Real KCD2 Document / Perk GUIDs
    private const string HostSkillbook = "942286d1-bffb-4ce6-8988-c02f4e500dd7";     // skillbook_marksmanship_lvl2_kcd2
    private const string HostLoreBook = "5214393d-b6ea-4a04-a1cf-38dc37deaa6c";      // loreBook_threeCrusaderKings
    private const string JoinerSkillbook = "33cc23d2-2f9d-4da8-a6c0-db130bbfe616";   // skillbook_thievery_I_kcd2
    private const string JoinerPartialBook = "d5f84a58-3f43-4ec4-8b29-5407665c89be"; // skillbook_strength_II_kcd2
    private const string JoinerLoreBook = "9b3cb525-6d94-4f44-9c74-bb1aff104212";    // troskovice_chronicle
    private const string DocRecipeAbsintium = "477821f4-91c4-45d6-95b2-3382e0d7350d"; // RecipeId = 2
    private const string PerkRecipeChamomile = "0e41c9bc-e760-479b-87bc-597d9716a581"; // recipe_id = 49

    private static byte[] StatGuidList(string name, params string[] guids)
    {
        var body = Cat(new[] { U32((uint)guids.Length) }.Concat(guids.Select(G)).ToArray());
        return Tlv(0x1779, Cat(Encoding.Latin1.GetBytes(name + "\0"), Tlv(0x3791, body)));
    }

    private static byte[] StatU32List(string name, params uint[] values)
    {
        var body = Cat(new[] { U32((uint)values.Length) }.Concat(values.Select(U32)).ToArray());
        return Tlv(0x1779, Cat(Encoding.Latin1.GetBytes(name + "\0"), Tlv(0x3792, body)));
    }

    private static byte[] BuildSaveWithBooks(
        uint seed,
        byte sideStamp,
        IReadOnlyCollection<uint> alchemyRecipes,
        IReadOnlyDictionary<string, float> studiedDocs,
        IReadOnlyCollection<string> readDocs,
        byte[]? custom352E = null,
        string[]? perks = null)
    {
        var stats = Cat(U32(0), U32(500u + sideStamp), U32(8), U32(1000u), U32(0xFFFFFFFF), U32(0));
        var skills = Cat(U32(2), U32(77u + sideStamp), U32(0xFFFFFFFF), U32(0));
        var states = new byte[24];
        BinaryPrimitives.WriteSingleLittleEndian(states, 80f + sideStamp);
        var perkNodes = perks is { Length: > 0 }
            ? Cat(perks.Select(pk => Tlv(0x03D8, Tlv(0x137E, Tlv(0x1379, Cat(G(pk), new byte[4]))))).ToArray())
            : Tlv(0x0001, [9]);
        var core = Cat(Tlv(0x1385, stats), Tlv(0x138D, skills), Tlv(0x138B, states), Tlv(0x137E, perkNodes));
        var main = Cat(Tlv(0x0927, core), Tlv(0x0928, U32(0)));
        var moneyItem = Tlv(0x0001, Cat(G($"20000000-0000-0000-0000-00000000000{sideStamp}"), U32(0), G(Groschen), Tlv(0x0000, U32(99u))));
        var inv = Cat(Tlv(0x0007, Cat(Tlv(0x0000, G("dddddddd-0000-0000-0000-00000000d004")), moneyItem)),
                      Tlv(0x0006, Tlv(0x0001, Tlv(0x0000, new byte[16]))));
        var henryRec = Tlv(0x115E, Cat(
            G(Henry), G(Shared),
            Tlv(0x12F9, Cat(Encoding.Latin1.GetBytes("Dude\0"), BitConverter.GetBytes(0x7777UL))),
            Tlv(0x12FB, main),
            Tlv(0x12FF, Tlv(0x1D2C, Cat(U32(1), U32(0x3F000000)))),
            Tlv(0x1301, inv)));

        var pay352B = WhsSave.BuildBooksAndAlchemyPayload(alchemyRecipes, studiedDocs, readDocs);
        var pay352E = custom352E ?? [0x2E, sideStamp, 2, 2];

        var rpg = Tlv(0x7308, Cat(
            Tlv(0x3529, Cat(Tlv(0x1160, new byte[4]), Tlv(0x1161, henryRec))),
            Tlv(0x352B, pay352B),
            Tlv(0x352C, Tlv(0x1F34, Encoding.ASCII.GetBytes("trosecko\0"))),
            Tlv(0x352D, [0x2D, sideStamp, 1, 1]),
            Tlv(0x352E, pay352E)));

        var ent = Tlv(0x7302, Cat(Tlv(0x0006, []), Tlv(0x000A, [1]), Tlv(0x000B, new byte[8] { 1, 0, 0, 0, sideStamp, 0, 0, 0 })));
        var pm = Tlv(0x7309, Cat(Tlv(0x0000, [0x90, sideStamp]), Tlv(0x0001, [0x91, sideStamp]), Tlv(0x0002, [0x92])));
        var gui = Tlv(0x7301, [0x71, sideStamp]);
        var cry = Tlv(0x01F7, Tlv(0x20A7, Cat(Encoding.ASCII.GetBytes("level\0"), Encoding.ASCII.GetBytes("trosecko"))));
        var body = Tlv(0x01F4, Cat(
            Tlv(0x01FB, U32(seed)),
            Tlv(0x01F6, Tlv(0x730A, [0x7A])),
            cry,
            Tlv(0x01F8, Cat(ent, rpg, pm, gui)),
            Tlv(0x01F9, Cat(Tlv(0x7302, Tlv(0x0002, [0x72, sideStamp])), Tlv(0x7305, [0x75])))));
        var raw = Cat(U32(23), body, Tlv(0x01FA, []));
        var desc = Encoding.UTF8.GetBytes("<SaveGame SaveType=\"QuickSave\" SaveId=\"1\" LevelName=\"trosecko\" BuildInfo=\"1.5.5-release_1_5\" GameMode=\"normal\"/>");
        return WhsSave.Deflate(desc, raw, new byte[44]);
    }

    private static WhsSave.BooksAndAlchemyData Read352B(byte[] saveFile)
    {
        var raw = WhsSave.Inflate(saveFile).Raw;
        var n = WhsSave.PathGet(raw, WhsSave.BooksAndAlchemyBlock);
        Assert.NotNull(n);
        return WhsSave.DecodeBooksAndAlchemy(WhsSave.Payload(raw, n.Value));
    }

    [Fact]
    public void Splicing_isolates_books_partial_study_progress_and_alchemy_recipes_per_player()
    {
        var hostFile = BuildSaveWithBooks(
            seed: 0x1111, sideStamp: 1,
            alchemyRecipes: [1u, 13u, 21u],
            studiedDocs: new Dictionary<string, float> { [HostSkillbook] = 1.0f },
            readDocs: [HostSkillbook, HostLoreBook]);

        var joinerFile = BuildSaveWithBooks(
            seed: 0x1111, sideStamp: 2,
            alchemyRecipes: [14u, 49u],
            studiedDocs: new Dictionary<string, float> { [JoinerSkillbook] = 1.0f, [JoinerPartialBook] = 0.45f },
            readDocs: [JoinerSkillbook, JoinerPartialBook, JoinerLoreBook]);

        var joinerParts = WhsSave.PartsFromFile(joinerFile, WhsSave.HenryParts.OriginSnapshot);
        Assert.True(joinerParts.Extensions.ContainsKey(WhsSave.BooksAndAlchemyExtensionKey));

        // Round-trip through .hblk v2 serialization
        var roundTripped = WhsSave.ParseBlock(WhsSave.SerializeBlock(joinerParts));
        var emptyQ = new Dictionary<string, string>(StringComparer.Ordinal);

        var res = WhsSave.SpliceParts(hostFile, roundTripped, emptyQ, WhsSave.QuestItemMode.Strip);
        Assert.True(WhsSave.Verify(res.File).Ok);
        Assert.Empty(WhsSave.CheckParts(hostFile, roundTripped, res.File, emptyQ, WhsSave.QuestItemMode.Strip));

        var spliced = Read352B(res.File);
        Assert.Equal([14u, 49u], spliced.AlchemyRecipeIds);
        Assert.DoesNotContain(HostSkillbook, spliced.ReadDocs);
        Assert.DoesNotContain(HostLoreBook, spliced.ReadDocs);
        Assert.DoesNotContain(HostSkillbook, spliced.StudiedDocs.Keys);
        Assert.Equal(1.0f, spliced.StudiedDocs[JoinerSkillbook]);
        Assert.Equal(0.45f, spliced.StudiedDocs[JoinerPartialBook], precision: 3);
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { JoinerSkillbook, JoinerPartialBook, JoinerLoreBook }, spliced.ReadDocs);
    }

    [Fact]
    public void Legacy_hblk_without_extension_reconstructs_joiner_books_and_brewed_or_read_alchemy_recipes_without_host_leak()
    {
        var hostFile = BuildSaveWithBooks(
            seed: 0x2222, sideStamp: 1,
            alchemyRecipes: [1u, 13u, 21u],
            studiedDocs: new Dictionary<string, float> { [HostSkillbook] = 1.0f },
            readDocs: [HostSkillbook, HostLoreBook]);

        // Joiner's personal 0x352E stats record:
        // - 1 skillbook studied to 100% (JoinerSkillbook)
        // - 3 docs read: JoinerSkillbook, JoinerLoreBook, DocRecipeAbsintium (recipe 2 learned by reading)
        // - 1 alchemy recipe brewed by doing: recipe 14 (Marigold Decoction, NOT in UniqueDocsRead and NOT a perk)
        // - 1 alchemy recipe perk in player_henry 0x137E: PerkRecipeChamomile (recipe 49)
        var joinerStats352E = Cat(
            StatGuidList("UniqueDocsFullyStudied", JoinerSkillbook),
            StatGuidList("UniqueDocsRead", JoinerSkillbook, JoinerLoreBook, DocRecipeAbsintium),
            StatU32List("UniqueRecipesPrepared", 14u));

        var joinerFile = BuildSaveWithBooks(
            seed: 0x2222, sideStamp: 2,
            alchemyRecipes: [2u, 14u, 49u],
            studiedDocs: new Dictionary<string, float> { [JoinerSkillbook] = 1.0f },
            readDocs: [JoinerSkillbook, JoinerLoreBook, DocRecipeAbsintium],
            custom352E: joinerStats352E,
            perks: [PerkRecipeChamomile]);

        // Strip the new extension to simulate a pre-0.65.2 .hblk v2 snapshot already sitting on disk.
        var legacyParts = WhsSave.PartsFromFile(joinerFile, WhsSave.HenryParts.OriginSnapshot);
        legacyParts.Extensions.Remove(WhsSave.BooksAndAlchemyExtensionKey);
        var legacyRoundTripped = WhsSave.ParseBlock(WhsSave.SerializeBlock(legacyParts));
        Assert.False(legacyRoundTripped.Extensions.ContainsKey(WhsSave.BooksAndAlchemyExtensionKey));

        var emptyQ = new Dictionary<string, string>(StringComparer.Ordinal);
        var res = WhsSave.SpliceParts(hostFile, legacyRoundTripped, emptyQ, WhsSave.QuestItemMode.Strip);
        Assert.True(WhsSave.Verify(res.File).Ok);
        Assert.Empty(WhsSave.CheckParts(hostFile, legacyRoundTripped, res.File, emptyQ, WhsSave.QuestItemMode.Strip));

        var migrated = Read352B(res.File);
        // Host's books and recipes are completely cleared for the joiner:
        Assert.DoesNotContain(HostSkillbook, migrated.ReadDocs);
        Assert.DoesNotContain(HostLoreBook, migrated.ReadDocs);
        Assert.DoesNotContain(HostSkillbook, migrated.StudiedDocs.Keys);
        // Joiner's own read books & studied skillbook are preserved:
        Assert.Single(migrated.StudiedDocs);
        Assert.Equal(1.0f, migrated.StudiedDocs[JoinerSkillbook]);
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { JoinerSkillbook, JoinerLoreBook, DocRecipeAbsintium }, migrated.ReadDocs);
        // Joiner's alchemy recipes from ALL 3 sources (reading=2, brewing-by-doing=14, perk=49) are preserved, host's (1, 13, 21) excluded:
        Assert.Equal([2u, 14u, 49u], migrated.AlchemyRecipeIds);
    }

    [Fact]
    public void Fresh_default_joiner_starts_with_empty_books_and_alchemy_instead_of_host_state()
    {
        var hostFile = BuildSaveWithBooks(
            seed: 0x3333, sideStamp: 1,
            alchemyRecipes: [1u, 13u, 49u],
            studiedDocs: new Dictionary<string, float> { [HostSkillbook] = 1.0f },
            readDocs: [HostSkillbook, HostLoreBook]);

        var freshParts = WhsSave.FreshDefaultParts(WhsSave.Inflate(hostFile).Raw);
        var emptyQ = new Dictionary<string, string>(StringComparer.Ordinal);
        var res = WhsSave.SpliceParts(hostFile, freshParts, emptyQ, WhsSave.QuestItemMode.Strip);
        Assert.True(WhsSave.Verify(res.File).Ok);
        Assert.Empty(WhsSave.CheckParts(hostFile, freshParts, res.File, emptyQ, WhsSave.QuestItemMode.Strip));

        var spliced = Read352B(res.File);
        Assert.Empty(spliced.AlchemyRecipeIds);
        Assert.Empty(spliced.StudiedDocs);
        Assert.Empty(spliced.ReadDocs);
    }

    [Fact]
    public void Corrupted_books_and_alchemy_extension_is_rejected_fail_closed()
    {
        var hostFile = BuildSaveWithBooks(
            seed: 0x4444, sideStamp: 1,
            alchemyRecipes: [49u],
            studiedDocs: new Dictionary<string, float>(),
            readDocs: []);

        var parts = WhsSave.PartsFromFile(hostFile, WhsSave.HenryParts.OriginSnapshot);
        parts.Extensions[WhsSave.BooksAndAlchemyExtensionKey] = [0xDE, 0xAD, 0xBE, 0xEF];
        var emptyQ = new Dictionary<string, string>(StringComparer.Ordinal);

        Assert.Throws<InvalidDataException>(() =>
            WhsSave.SpliceParts(hostFile, parts, emptyQ, WhsSave.QuestItemMode.Strip));
    }

    [Fact]
    public void Real_saves_roundtrip_and_legacy_reconstruct_match_exact_352b()
    {
        string savesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games", "kingdomcome2", "saves");
        string hostPath = Path.Combine(savesRoot, "playline1", "save764.whs");
        string joinerPath = Path.Combine(savesRoot, "playline3", "quicksave022.whs");
        if (!File.Exists(hostPath) || !File.Exists(joinerPath)) return;

        var hostBytes = WhsSave.ReadShared(hostPath);
        var joinerBytes = WhsSave.ReadShared(joinerPath);

        // Verify Option A legacy reconstruction matches the real host save's 0x352B exactly (books + brewed/read/perk alchemy)
        var hostParts = WhsSave.PartsFromFile(hostBytes, WhsSave.HenryParts.OriginSnapshot);
        var hostActual = WhsSave.DecodeBooksAndAlchemy(hostParts.Extensions[WhsSave.BooksAndAlchemyExtensionKey]);
        var hostRecon = WhsSave.DecodeBooksAndAlchemy(WhsSave.ReconstructBooksAndAlchemyFromLegacyParts(hostParts));
        Assert.Equal(hostActual.AlchemyRecipeIds.OrderBy(x => x), hostRecon.AlchemyRecipeIds.OrderBy(x => x));
        Assert.Equal(hostActual.StudiedDocs.Keys.OrderBy(x => x), hostRecon.StudiedDocs.Keys.OrderBy(x => x));
        Assert.Equal(hostActual.ReadDocs, hostRecon.ReadDocs);

        // Verify splicing joiner (0 books read, recipe 49 only) into host (6 studied, 15 read, recipes 2,13,14,49)
        var joinerParts = WhsSave.PartsFromFile(joinerBytes, WhsSave.HenryParts.OriginSnapshot);
        var joinerRound = WhsSave.ParseBlock(WhsSave.SerializeBlock(joinerParts));
        var emptyQ = new Dictionary<string, string>(StringComparer.Ordinal);
        var res = WhsSave.SpliceParts(hostBytes, joinerRound, emptyQ, WhsSave.QuestItemMode.Strip);
        Assert.True(WhsSave.Verify(res.File).Ok);
        Assert.Empty(WhsSave.CheckParts(hostBytes, joinerRound, res.File, emptyQ, WhsSave.QuestItemMode.Strip));

        var spliced = Read352B(res.File);
        Assert.Empty(spliced.StudiedDocs);
        Assert.Empty(spliced.ReadDocs);
        Assert.Equal([49u], spliced.AlchemyRecipeIds);
    }
}
