// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KcdMp.Client;

/// <summary>
/// Per-player book/document reading progress and alchemy recipe book persistence via
/// <see cref="WhsSave.ISaveExtension"/> (<c>Order = 30</c>).
///
/// Splices RPGModule <c>01f4/01f8/7308/352b</c> per player:
/// <list type="bullet">
///   <item><c>0x1FA1 / 0x0702</c>: alchemy recipe book entries (<c>N * [u32 recipeId][u32 flags=0x1FFFFFFF][u32 0]</c>).</item>
///   <item><c>0x130F / 0x7848</c>: skillbook study progress (<c>[u32 n][n * (16B guid, f32 progress)]</c>) and read document flags (<c>[u32 m][m * (16B guid, u8 flag)]</c>).</item>
/// </list>
/// When splicing a legacy <c>.hblk</c> snapshot that predates this extension, reconstructs the joiner's personal
/// <c>0x352B</c> from their own already-spliced <c>01f4/01f8/7308/352e</c> statistics (<c>UniqueDocsFullyStudied</c>,
/// <c>UniqueDocsRead</c>, <c>UniqueRecipesPrepared</c>) plus their <c>player_henry</c> <c>0x137E</c> alchemy recipe perks
/// so neither host-read books nor host-learned recipes leak onto the joiner, while preserving everything the joiner
/// read, studied, or learned by brewing.
/// </summary>
public static partial class WhsSave
{
    public const string BooksAndAlchemyExtensionKey = "books_and_alchemy";
    internal static readonly ushort[] BooksAndAlchemyBlock = [0x01F4, 0x01F8, 0x7308, 0x352B];

    private const ushort TagAlchemyRecipes = 0x1FA1;
    private const ushort TagAlchemyRecipesBody = 0x0702;
    private const ushort TagDocuments = 0x130F;
    private const ushort TagDocumentsBody = 0x7848;
    private const uint DefaultAlchemyRecipeFlags = 0x1FFFFFFFu;
    private const int MaxBookEntries = 100_000;

    private static readonly object RecipeMapLock = new();
    private static string? LoadedRecipeTablesPath;

    // Vanilla KCD2 Document GUID -> AlchemyRecipe RecipeId (Libs/Tables/item/item*.xml <Document RecipeId="...">).
    private static readonly Dictionary<string, uint> DocToAlchemyRecipeId = new(StringComparer.OrdinalIgnoreCase)
    {
        ["9f540535-0255-4049-aaee-9a0cbc15fc24"] = 1u,   // recipe_hairodogPotion
        ["477821f4-91c4-45d6-95b2-3382e0d7350d"] = 2u,   // recipe_absintiumPotion
        ["c5718b58-0082-412d-ae93-2ef6cf46ecd7"] = 3u,   // recipe_antidotePotion
        ["2cd02a0f-d7e3-44c3-ac8f-7b6da6ac3f37"] = 4u,   // recipe_bowmansBrewPotion
        ["a955dc3d-1327-40d2-a9ea-bb2d06f576ec"] = 5u,   // recipe_banePotion
        ["5eb14c68-d99c-4a11-a260-51cbf2a9d2a2"] = 6u,   // recipe_bardPotion
        ["b3ee8c6a-9f16-45aa-88cb-6d0a4698d96b"] = 12u,  // recipe_energyPotion
        ["f65708b5-f7bb-4ee0-adc3-bddc426976f5"] = 13u,  // recipe_savePotion
        ["325afbbb-3f0c-4d79-a990-0a3124a44907"] = 14u,  // recipe_healthSmallPotion
        ["20fa3692-2e69-4562-8949-48fcf81fc813"] = 16u,  // recipe_hoochPotion
        ["604529f5-ba8b-46e8-8210-2683d67d6dbb"] = 17u,  // recipe_aesopPotion
        ["deb7aff1-5fee-4341-8703-d9de7f7cce2f"] = 18u,  // recipe_embrocationPotion
        ["32ad55e4-fb31-406c-a8d0-706872ba206e"] = 21u,  // recipe_nighthawkPotion
        ["e281d7f6-afd9-46c5-8f73-8f1b7290437b"] = 22u,  // recipe_paralysisPotion
        ["67b39af3-6074-4acc-8b28-f11ce62faeff"] = 25u,  // recipe_sleepPotion
        ["e96ac6a4-f494-4b70-9270-7d2f967c59b6"] = 26u,  // recipe_sneakPotion
        ["6039016f-464c-486e-8bb7-f4fe160dbe88"] = 27u,  // recipe_staminaPotion
        ["5538d184-00b8-4604-a68d-9eabbef1f591"] = 30u,  // recipe_vitalityPotion
        ["7c621760-e296-4069-9303-14c05f1745ba"] = 43u,  // recipe_respecPotion
        ["153ff47b-7b60-4582-b5fb-b373ecdf36bc"] = 49u,  // recipe_chamomileDecoction
        ["b224ffbd-7e36-44f3-9cff-07966a6c8287"] = 50u,  // recipe_painkillerPotion
        ["d0952501-4e64-406c-bfdb-6768fa82ccfd"] = 51u,  // recipe_fevertonicPotion
        ["0531cc2d-29c2-42e6-a706-013e464de93f"] = 52u,  // recipe_perfumeShortStrong
        ["1d04fc79-0a9d-4dac-b052-d2af9377c18d"] = 53u,  // recipe_perfumeLongWeak
        ["5e161a0d-ed7c-409a-aaa9-180c596ba03c"] = 54u,  // recipe_shotBall
        ["a5eedab1-4c1e-4704-a26e-393b9fcd123c"] = 55u,  // recipe_shotScatter
        ["aa1e5987-0b18-41a0-ad20-ec08d9e248c0"] = 56u,  // recipe_soap
        ["55127dd1-c08f-4d88-9ca3-8c93870ebef8"] = 58u,  // recipe_morovyOblek_aetherOil
        ["d71f031c-096c-4468-9a3a-b498278f14cc"] = 59u,  // recipe_antiPlaguePotion
        ["fbb4fce3-0b4b-4d9e-bd28-e1283075802c"] = 60u,  // reciple_antiInflammatoryPotion
    };

    // Vanilla KCD2 Perk GUID -> AlchemyRecipe RecipeId (Libs/Tables/rpg/perk_recipe.xml).
    private static readonly Dictionary<string, uint> PerkToAlchemyRecipeId = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0a545731-e870-41ce-856c-bb518d92f034"] = 1u,
        ["a819961d-e452-4909-814f-b853a193715c"] = 2u,
        ["94d62267-ff23-4a93-a301-9c818c51ce41"] = 3u,
        ["24f5eb8e-8812-4c08-a7b1-d6589ce54704"] = 4u,
        ["519db599-76d4-4703-8c31-486fae00e473"] = 4u,
        ["e6189424-44db-486a-916a-ab3200b85eea"] = 5u,
        ["e28dbe1b-38e7-4001-8f24-23a0da71663b"] = 6u,
        ["809ec8dd-39a1-413a-8512-44c2d4140c74"] = 12u,
        ["340a80aa-9952-4b5a-8c9a-f1fdf3425c0f"] = 13u,
        ["364a361b-c447-4e14-8f87-b1964a8c5975"] = 14u,
        ["7f51650a-75fe-43ed-a555-c5511b9e086e"] = 16u,
        ["39bf333d-47ca-43d6-9fac-32672bf32b37"] = 17u,
        ["d895f6e8-492c-4d88-b19f-aa1f848feb6c"] = 18u,
        ["88accbf1-a905-422a-a4fb-e7114206f352"] = 21u,
        ["431e0ff9-5379-41d6-ba17-92f978d45c11"] = 22u,
        ["a0bb8587-46da-4f7d-b383-71f5357a9fe4"] = 25u,
        ["00e72786-0b56-481b-995f-1ef6567293f6"] = 26u,
        ["989bd500-5d82-4613-b47c-5f01fbf4a75d"] = 27u,
        ["17cf675c-789a-42e0-a9b7-eca55048ec8c"] = 30u,
        ["b58e15f5-f081-41a2-b1a0-7897202d621c"] = 43u,
        ["0e41c9bc-e760-479b-87bc-597d9716a581"] = 49u,
        ["844f6a78-37b7-4dbb-905d-0ca53e0c1290"] = 50u,
        ["b8a82dc8-0eea-4da6-b6ad-c3e57467e187"] = 51u,
        ["4d061c07-c720-4122-95c5-6dd3a12ee7d8"] = 52u,
        ["781dc8f4-3e57-4f08-b0f3-5d55a0868375"] = 53u,
        ["9b6a59eb-f0aa-4d93-a71d-70dfb26b847c"] = 54u,
        ["5f4d8ed9-08a2-4ff7-932b-d0c5722cb487"] = 55u,
        ["f36cb43a-b110-42a3-b5fd-92024f7bb6a7"] = 56u,
        ["680b5ac7-83a3-4fee-a149-7b20eb25e2c0"] = 57u,
        ["016c849d-c806-4372-b8c8-c04d6e5bb94c"] = 58u,
        ["6a27bb32-8cf7-4429-ad4b-cb299cf7b014"] = 59u,
        ["583788dd-13c8-4773-b420-8943a859890b"] = 60u,
    };

    public sealed record BooksAndAlchemyData(
        List<uint> AlchemyRecipeIds,
        Dictionary<string, float> StudiedDocs,
        HashSet<string> ReadDocs);

    /// <summary>
    /// Merge any additional <c>&lt;Document RecipeId="..."&gt;</c> and <c>&lt;perk_recipe&gt;</c> rows from
    /// <paramref name="tablesPak"/> into the built-in alchemy recipe lookup maps (for DLC/mod recipes during
    /// one-time legacy <c>.hblk</c> migration). Best-effort; never throws on missing/unreadable files.
    /// </summary>
    public static void EnsureAlchemyRecipeMapsLoaded(string? tablesPak)
    {
        if (string.IsNullOrEmpty(tablesPak) || !File.Exists(tablesPak)) return;
        lock (RecipeMapLock)
        {
            if (string.Equals(LoadedRecipeTablesPath, tablesPak, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var docRx = new Regex(@"<Document\b([^>]*)>", RegexOptions.CultureInvariant);
                var perkRx = new Regex(@"<perk_recipe\b([^>]*)>", RegexOptions.CultureInvariant);
                var gidRx = new Regex(@"\bId=""([0-9a-fA-F-]{36})""", RegexOptions.CultureInvariant);
                var docRidRx = new Regex(@"\bRecipeId=""(\d+)""", RegexOptions.CultureInvariant);
                var pidRx = new Regex(@"\bperk_id=""([0-9a-fA-F-]{36})""", RegexOptions.CultureInvariant);
                var perkRidRx = new Regex(@"\brecipe_id=""(\d+)""", RegexOptions.CultureInvariant);

                using var z = ZipFile.OpenRead(tablesPak);
                foreach (var e in z.Entries)
                {
                    string low = e.FullName.ToLowerInvariant();
                    if (!low.EndsWith(".xml", StringComparison.Ordinal)) continue;
                    bool isItem = low.StartsWith("libs/tables/item/item", StringComparison.Ordinal);
                    bool isPerkRecipe = low == "libs/tables/rpg/perk_recipe.xml";
                    if (!isItem && !isPerkRecipe) continue;

                    string text;
                    using (var s = e.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); text = Encoding.Latin1.GetString(ms.ToArray()); }
                    if (isItem)
                    {
                        foreach (Match m in docRx.Matches(text))
                        {
                            string attrs = m.Groups[1].Value;
                            var g = gidRx.Match(attrs);
                            var r = docRidRx.Match(attrs);
                            if (g.Success && r.Success && uint.TryParse(r.Groups[1].Value, out uint rid))
                                DocToAlchemyRecipeId[g.Groups[1].Value.ToLowerInvariant()] = rid;
                        }
                    }
                    else
                    {
                        foreach (Match m in perkRx.Matches(text))
                        {
                            string attrs = m.Groups[1].Value;
                            var p = pidRx.Match(attrs);
                            var r = perkRidRx.Match(attrs);
                            if (p.Success && r.Success && uint.TryParse(r.Groups[1].Value, out uint rid))
                                PerkToAlchemyRecipeId[p.Groups[1].Value.ToLowerInvariant()] = rid;
                        }
                    }
                }
                LoadedRecipeTablesPath = tablesPak;
            }
            catch
            {
                // Built-in vanilla tables remain intact.
            }
        }
    }

    /// <summary>True when <paramref name="payload"/> is a valid KCD2 <c>01f4/01f8/7308/352b</c> payload.</summary>
    public static bool IsValidBooksAndAlchemyPayload(byte[]? payload) =>
        TryDecodeBooksAndAlchemy(payload, out _);

    /// <summary>Decode <c>01f4/01f8/7308/352b</c> into alchemy recipe IDs, studied book progress, and read document GUIDs.</summary>
    public static BooksAndAlchemyData DecodeBooksAndAlchemy(byte[] payload)
    {
        if (!TryDecodeBooksAndAlchemy(payload, out var data))
            throw new InvalidDataException("01f4/01f8/7308/352b books_and_alchemy payload is malformed");
        return data;
    }

    public static bool TryDecodeBooksAndAlchemy(byte[]? payload, out BooksAndAlchemyData data)
    {
        data = new BooksAndAlchemyData([], new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (payload is not { Length: > 0 }) return false;
        var kids = Children(payload, 0, payload.Length);
        if (kids is null || kids.Count == 0) return false;

        bool sawAlchemy = false, sawDocs = false;
        var recipes = new List<uint>();
        var studied = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var k in kids)
        {
            if (k.Tag == TagAlchemyRecipes)
            {
                if (sawAlchemy) return false;
                sawAlchemy = true;
                var sub = Children(payload, k.PayloadOff, k.End);
                if (sub is null || sub.Count != 1 || sub[0].Tag != TagAlchemyRecipesBody) return false;
                var body = sub[0];
                if (body.Len % 12 != 0) return false;
                int count = body.Len / 12;
                if (count > MaxBookEntries) return false;
                for (int i = 0; i < count; i++)
                {
                    int off = body.PayloadOff + i * 12;
                    recipes.Add(BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(off, 4)));
                }
            }
            else if (k.Tag == TagDocuments)
            {
                if (sawDocs) return false;
                sawDocs = true;
                var sub = Children(payload, k.PayloadOff, k.End);
                if (sub is null || sub.Count != 1 || sub[0].Tag != TagDocumentsBody) return false;
                var body = sub[0];
                if (body.Len < 8) return false;
                int pos = body.PayloadOff;
                uint studyCount = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(pos, 4));
                pos += 4;
                if (studyCount > MaxBookEntries || (long)studyCount * 20 + 4 > body.End - pos) return false;
                for (uint i = 0; i < studyCount; i++)
                {
                    string guid = GuidStr(payload.AsSpan(pos, 16));
                    float prog = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(pos + 16, 4));
                    if (!float.IsFinite(prog)) return false;
                    studied[guid] = prog;
                    pos += 20;
                }
                uint readCount = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(pos, 4));
                pos += 4;
                if (readCount > MaxBookEntries || (long)readCount * 17 != body.End - pos) return false;
                for (uint i = 0; i < readCount; i++)
                {
                    string guid = GuidStr(payload.AsSpan(pos, 16));
                    byte flag = payload[pos + 16];
                    if (flag != 0) read.Add(guid);
                    pos += 17;
                }
            }
        }

        if (!sawAlchemy || !sawDocs) return false;
        data = new BooksAndAlchemyData(recipes, studied, read);
        return true;
    }

    /// <summary>Encode a valid KCD2 <c>01f4/01f8/7308/352b</c> payload from structured alchemy recipe IDs, studied progress, and read document GUIDs.</summary>
    public static byte[] BuildBooksAndAlchemyPayload(
        IReadOnlyCollection<uint> alchemyRecipeIds,
        IReadOnlyDictionary<string, float> studiedDocs,
        IReadOnlyCollection<string> readDocs)
    {
        static byte[] WrapTlv(ushort tag, ReadOnlySpan<byte> body)
        {
            var buf = new byte[6 + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, tag);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(2), (uint)body.Length);
            body.CopyTo(buf.AsSpan(6));
            return buf;
        }

        var sortedRecipes = alchemyRecipeIds.Distinct().OrderBy(id => id).ToList();
        var alchemyBody = new byte[sortedRecipes.Count * 12];
        for (int i = 0; i < sortedRecipes.Count; i++)
        {
            int off = i * 12;
            BinaryPrimitives.WriteUInt32LittleEndian(alchemyBody.AsSpan(off, 4), sortedRecipes[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(alchemyBody.AsSpan(off + 4, 4), DefaultAlchemyRecipeFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(alchemyBody.AsSpan(off + 8, 4), 0u);
        }
        var node1FA1 = WrapTlv(TagAlchemyRecipes, WrapTlv(TagAlchemyRecipesBody, alchemyBody));

        var sortedStudied = studiedDocs.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var sortedRead = readDocs.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
        var docsBody = new byte[4 + sortedStudied.Count * 20 + 4 + sortedRead.Count * 17];
        int pos = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(docsBody.AsSpan(pos, 4), (uint)sortedStudied.Count);
        pos += 4;
        foreach (var (guid, prog) in sortedStudied)
        {
            new Guid(guid).TryWriteBytes(docsBody.AsSpan(pos, 16));
            BinaryPrimitives.WriteSingleLittleEndian(docsBody.AsSpan(pos + 16, 4), prog);
            pos += 20;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(docsBody.AsSpan(pos, 4), (uint)sortedRead.Count);
        pos += 4;
        foreach (var guid in sortedRead)
        {
            new Guid(guid).TryWriteBytes(docsBody.AsSpan(pos, 16));
            docsBody[pos + 16] = 1;
            pos += 17;
        }
        var node130F = WrapTlv(TagDocuments, WrapTlv(TagDocumentsBody, docsBody));

        var combined = new byte[node1FA1.Length + node130F.Length];
        node1FA1.CopyTo(combined, 0);
        node130F.CopyTo(combined, node1FA1.Length);
        return combined;
    }

    /// <summary>Empty <c>0x352B</c> payload (0 alchemy recipes, 0 studied books, 0 read books), matching a brand-new KCD2 game.</summary>
    public static byte[] EmptyBooksAndAlchemyPayload() =>
        BuildBooksAndAlchemyPayload([], new Dictionary<string, float>(), []);

    /// <summary>
    /// Reconstruct a joiner's personal <c>01f4/01f8/7308/352b</c> payload from a legacy <c>.hblk</c> snapshot that
    /// lacks the <c>books_and_alchemy</c> extension (or from <c>OriginFreshDefault</c>, yielding an empty payload).
    /// Reads <c>UniqueDocsFullyStudied</c>, <c>UniqueDocsRead</c>, and <c>UniqueRecipesPrepared</c> from
    /// <c>parts.Side[0]</c> (<c>0x352E</c>) and alchemy recipe perks from <c>parts.Record</c> (<c>0x137E</c>).
    /// </summary>
    public static byte[] ReconstructBooksAndAlchemyFromLegacyParts(HenryParts parts)
    {
        var studied = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recipes = new HashSet<uint>();

        // 1. Parse personal statistics from SideBlocks[0] (01f4/01f8/7308/352e) when present and valid.
        if (parts.Side is { Length: > 0 } && parts.Side[0] is { Length: > 0 } statsPayload)
        {
            var statNodes = Children(statsPayload, 0, statsPayload.Length);
            if (statNodes is not null)
            {
                foreach (var n in statNodes)
                {
                    if (n.Tag != 0x1779 || n.Len < 8) continue;
                    var span = statsPayload.AsSpan(n.PayloadOff, n.Len);
                    int nul = span.IndexOf((byte)0);
                    if (nul <= 0 || nul + 7 > span.Length) continue;
                    string statName = Encoding.Latin1.GetString(span[..nul]);
                    if (statName is not ("UniqueDocsFullyStudied" or "UniqueDocsRead" or "UniqueRecipesPrepared"))
                        continue;

                    var sub = Children(statsPayload, n.PayloadOff + nul + 1, n.End);
                    if (sub is null || sub.Count != 1) continue;
                    var valNode = sub[0];
                    if (valNode.Len < 4) continue;
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(statsPayload.AsSpan(valNode.PayloadOff, 4));
                    if (count > MaxBookEntries) continue;

                    if (valNode.Tag == 0x3791 && 4L + (long)count * 16 == valNode.Len)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            string guid = GuidStr(statsPayload.AsSpan(valNode.PayloadOff + 4 + (int)i * 16, 16));
                            if (statName == "UniqueDocsFullyStudied")
                            {
                                studied[guid] = 1.0f;
                                read.Add(guid);
                            }
                            else
                            {
                                read.Add(guid);
                            }
                        }
                    }
                    else if (valNode.Tag == 0x3792 && statName == "UniqueRecipesPrepared" && 4L + (long)count * 4 == valNode.Len)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            uint rid = BinaryPrimitives.ReadUInt32LittleEndian(statsPayload.AsSpan(valNode.PayloadOff + 4 + (int)i * 4, 4));
                            recipes.Add(rid);
                        }
                    }
                }
            }
        }

        // 2. Map read alchemy recipe documents and player_henry 0x137E alchemy recipe perks -> recipe IDs.
        lock (RecipeMapLock)
        {
            foreach (var docGuid in read)
                if (DocToAlchemyRecipeId.TryGetValue(docGuid, out uint rid))
                    recipes.Add(rid);

            if (parts.Record is { Length: >= 38 })
            {
                try
                {
                    var soul = DecodePlayerSoul(parts.Record, RecordNode(parts.Record));
                    if (soul.Scalars.TryGetValue("perks", out var perkCsv) && !string.IsNullOrEmpty(perkCsv))
                    {
                        foreach (var pk in perkCsv.Split(',', StringSplitOptions.RemoveEmptyEntries))
                            if (PerkToAlchemyRecipeId.TryGetValue(pk, out uint rid))
                                recipes.Add(rid);
                    }
                }
                catch
                {
                    // Synthetic/minimal Henry records without perks simply contribute no perk recipes.
                }
            }
        }

        return BuildBooksAndAlchemyPayload(recipes, studied, read);
    }

    private static byte[] ResolveTargetBooksAndAlchemyPayload(HenryParts parts)
    {
        if (parts.Extensions.TryGetValue(BooksAndAlchemyExtensionKey, out var extPay) && extPay.Length > 0)
        {
            if (!IsValidBooksAndAlchemyPayload(extPay))
                throw new InvalidDataException("books_and_alchemy extension is not a valid 0x352B TLV payload");
            return extPay;
        }
        return ReconstructBooksAndAlchemyFromLegacyParts(parts);
    }

    private sealed class BooksAndRecipesSaveExtension : ISaveExtension
    {
        public static readonly BooksAndRecipesSaveExtension Instance = new();
        public int Order => 30;

        public void Extract(byte[] raw, HenryParts parts, HashSet<string> henryOwnedItemIds)
        {
            if (PathGet(raw, BooksAndAlchemyBlock) is Node n352b && n352b.Len > 0)
            {
                var pay = Payload(raw, n352b);
                if (IsValidBooksAndAlchemyPayload(pay))
                    parts.Extensions[BooksAndAlchemyExtensionKey] = pay;
            }
        }

        public void AddBlockJobs(byte[] hostRaw, HenryParts parts, Dictionary<string, string> qclasses,
                                 QuestItemMode mode, SpliceReport rep, List<(ushort[] Tags, byte[] Payload)> jobs)
        {
            if (PathGet(hostRaw, BooksAndAlchemyBlock) is not Node h352b) return;
            if (!IsValidBooksAndAlchemyPayload(Payload(hostRaw, h352b))) return;

            jobs.Add((BooksAndAlchemyBlock, ResolveTargetBooksAndAlchemyPayload(parts)));
        }

        public void AddSplicedPaths(byte[] hostRaw, HenryParts parts, HashSet<string> splicedPaths)
        {
            if (PathGet(hostRaw, BooksAndAlchemyBlock) is Node h352b
                && IsValidBooksAndAlchemyPayload(Payload(hostRaw, h352b)))
            {
                splicedPaths.Add(PathText(BooksAndAlchemyBlock));
            }
        }

        public void CheckSpliced(byte[] hostRaw, byte[] outRaw, HenryParts parts, Dictionary<string, string> qclasses,
                                 QuestItemMode mode, List<string> fails)
        {
            if (PathGet(hostRaw, BooksAndAlchemyBlock) is not Node h352b) return;
            if (!IsValidBooksAndAlchemyPayload(Payload(hostRaw, h352b))) return;

            if (PathGet(outRaw, BooksAndAlchemyBlock) is not Node o352b)
            {
                fails.Add("BooksAndAlchemy 01f4/01f8/7308/352b missing in output");
                return;
            }

            try
            {
                var expected = ResolveTargetBooksAndAlchemyPayload(parts);
                if (!Payload(outRaw, o352b).AsSpan().SequenceEqual(expected))
                    fails.Add("spliced block is not the joiner's: " + PathText(BooksAndAlchemyBlock));
            }
            catch (InvalidDataException ex)
            {
                fails.Add("books_and_alchemy invalid: " + ex.Message);
            }
        }
    }

    internal static class BooksAndRecipesModuleInitializer
    {
        [ModuleInitializer]
        internal static void Init() => RegisterExtension(BooksAndRecipesSaveExtension.Instance);
    }
}
