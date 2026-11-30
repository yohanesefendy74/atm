using System.Data;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace GudangAtm.Api;

/// Endpoint krani (dipakai aplikasi HP lewat Bearer token dan web lewat cookie).
public static class KraniEndpoints
{
    static IResult Bad(string message) => Results.BadRequest(new { message });
    static string? Empty(string? s) => Helpers.Empty(s);
    static string? Whs(string? s) => Helpers.Whs(s);
    static string? State(string? s) => Helpers.State(s);
    static string? ValidateLines(List<DocLine> lines) => Helpers.ValidateLines(lines);

    static Task<SavedDoc> SaveDoc(SqlConnection db, ClaimsPrincipal u, string objType, string trxCode, string whsCode, string noMobil,
        string? containerNo, DateTime? docDate, List<(DocLine line, int flag)> lines) =>
        Helpers.SaveDoc(db, u, objType, trxCode, whsCode, noMobil, containerNo, docDate, lines);

    public static void MapKrani(this RouteGroupBuilder api, Func<SqlConnection> dbf)
    {
        // ---------------------------------------------------------------- Master
        api.MapGet("/warehouses", async (ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.Warehouses, new { userId = u.UserId() }));
        });

        api.MapGet("/items", async (string? q) =>
        {
            var term = (q ?? "").Trim();
            if (term.Length > 50) term = term[..50];
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.Items, new { q = $"%{term}%" }));
        });

        api.MapGet("/brands", async () =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync<string>(Sql.Brands));
        });

        // ---------------------------------------------------------------- Dokumen
        api.MapGet("/docs", async (string kind, ClaimsPrincipal u) =>
        {
            var objTypes = kind == "inbound" ? new[] { "6730" } : new[] { "6710", "6720" };
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.DocList, new { bplId = u.BplId(), userId = u.UserId(), objTypes }));
        });

        api.MapGet("/docs/{objType}/{docEntry:long}", async (string objType, long docEntry, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            var h = await db.QueryFirstOrDefaultAsync<DocHeaderRow>(Sql.DocHeader, new { objType, docEntry, bplId = u.BplId(), userId = u.UserId() });
            if (h is null) return Results.NotFound(new { message = "Dokumen tidak ditemukan" });
            var lines = await db.QueryAsync(Sql.DocLines, new { objType, docEntry });
            return Results.Ok(new { header = h, lines });
        });

        api.MapPost("/inbound", async (InboundRequest req, ClaimsPrincipal u, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.NoMobil)) return Bad("No. mobil wajib diisi");
            var herr = Helpers.ValidateHeader(req.NoMobil, req.ContainerNo, req.Lines?.Count ?? 0);
            if (herr is not null) return Bad(herr);
            if (req.Lines is null || req.Lines.Count == 0) return Bad("Detail barang masih kosong");
            var err = ValidateLines(req.Lines);
            if (err is not null) return Bad(err);

            await using var db = dbf();
            await db.OpenAsync();
            var isTitipan = await db.QueryFirstOrDefaultAsync<bool?>(Sql.WarehouseAccess,
                new { userId = u.UserId(), whsCode = req.WhsCode });
            if (isTitipan is null) return Bad($"Warehouse {req.WhsCode} tidak ada di hak akses Anda");
            var (rerr, roomTitipan) = await Helpers.CekRuangan(db, req.WhsCode, req.Lines.Select(l => l.KodeRuangan), "tujuan");
            if (rerr is not null) return Bad(rerr);
            // Titipan = sifat barang. Gudang titipan: selalu titipan. Ruangan titipan boleh berisi non-titipan; barang titipan wajib di ruangan titipan.
            var titipan = isTitipan.Value || (req.Titipan ?? roomTitipan);
            if (titipan && !roomTitipan) return Bad("Barang titipan hanya boleh di ruangan titipan");

            var saved = await SaveDoc(db, u, "6730", titipan ? "BT" : "IB", req.WhsCode, req.NoMobil,
                req.ContainerNo, req.DocDate, req.Lines.Select(l => (l with { Titipan = titipan, NoBL = titipan ? null : l.NoBL }, 1)).ToList());
            await Audit.Safe(db, u, ctx, "CREATE", saved.ObjType, saved.DocEntry, $"{saved.TrxCode} {req.Lines.Count} baris");
            return Results.Ok(saved);
        });

        api.MapPost("/outbound", async (OutboundRequest req, ClaimsPrincipal u, HttpContext ctx) =>
        {
            var jenis = (req.Jenis ?? "").Trim().ToUpperInvariant();
            if (jenis is not ("OB" or "KR" or "RP")) return Bad("Jenis transaksi harus OB, KR atau RP");
            if (string.IsNullOrWhiteSpace(req.NoMobil) && jenis == "OB") return Bad("No. mobil wajib diisi");
            var outLines = req.OutLines ?? new List<DocLine>();
            var inLines = req.InLines ?? new List<DocLine>();
            var scrapLines = req.ScrapLines ?? new List<DocLine>();
            if (outLines.Count == 0) return Bad("Belum ada palet yang discan");
            if (scrapLines.Count > 0 && jenis != "RP") return Bad("Scrap hanya untuk Repacking");
            if (jenis == "OB" && inLines.Count > 0) return Bad("Item Inbound hanya untuk KR / RP");
            var err = Helpers.ValidateHeader(req.NoMobil ?? "", req.ContainerNo, outLines.Count + inLines.Count, mobilRequired: jenis == "OB")
                      ?? ValidateLines(outLines) ?? ValidateLines(inLines) ?? (scrapLines.Count > 0 ? ValidateLines(scrapLines) : null);
            if (err is not null) return Bad(err);

            await using var db = dbf();
            await db.OpenAsync();
            var isTitipan = await db.QueryFirstOrDefaultAsync<bool?>(Sql.WarehouseAccess,
                new { userId = u.UserId(), whsCode = req.WhsCode });
            if (isTitipan is null) return Bad($"Warehouse {req.WhsCode} tidak ada di hak akses Anda");
            if (isTitipan.Value && jenis != "OB") return Bad("KR dan RP tidak boleh di warehouse titipan");
            // Sifat barang keluar mengikuti stok sumber yang dipilih krani (aplikasi lama tanpa tanda: ikut ruangan / gudang)

            // Aturan v2: alasan wajib (KR), selisih berat Repacking, ruangan tidak boleh titipan untuk KR/RP
            decimal? selisih = null;
            // Scrap: kode item khusus dari master WHS_ItemScrap; hasil Repacking tidak boleh memakai kode scrap
            var kodeScrap = (await db.QueryAsync<string>("SELECT s.ItemCode FROM WHS_ItemScrap s JOIN OITM i ON i.ItemCode = s.ItemCode WHERE s.Aktif = 1")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bukanScrap = scrapLines.FirstOrDefault(l => !kodeScrap.Contains(l.ItemCode.Trim()));
            if (bukanScrap is not null) return Bad($"{bukanScrap.ItemCode} bukan item scrap aktif di SAP (Master Data · Item Scrap)");
            var hasilScrap = inLines.FirstOrDefault(l => kodeScrap.Contains(l.ItemCode.Trim()));
            if (hasilScrap is not null) return Bad($"{hasilScrap.ItemCode} adalah kode scrap · masukkan di bagian Scrap, bukan Hasil");
            if (jenis == "KR" && string.IsNullOrWhiteSpace(req.AlasanKode)) return Bad("Alasan penyesuaian wajib dipilih");
            if (req.AlasanKode == "lain" && (req.Catatan ?? "").Trim().Length < 5) return Bad("Catatan minimal 5 huruf bila alasan 'lain'");
            // Scrap diperlakukan seperti item masuk (ruangan tujuan & BL sumber wajib); dipisah lagi sebelum disimpan
            var nHasil = inLines.Count;
            inLines = inLines.Concat(scrapLines).ToList();
            // Ruangan wajib: keluar = ruangan SUMBER (stok item+container per ruangan), masuk = ruangan TUJUAN.
            if (!string.IsNullOrWhiteSpace(req.KodeRuangan))
                inLines = inLines.Select(l => string.IsNullOrWhiteSpace(l.KodeRuangan) ? l with { KodeRuangan = req.KodeRuangan } : l).ToList();
            var (rerr, srcRoomTitipan) = await Helpers.CekRuangan(db, req.WhsCode, outLines.Select(l => l.KodeRuangan), "sumber");
            if (rerr is not null) return Bad(rerr);
            var tset = new HashSet<bool>();
            foreach (var l in outLines)
                tset.Add(isTitipan.Value || (l.Titipan ?? await db.ExecuteScalarAsync<bool>("SELECT ISNULL(Titipan, 0) FROM WHS_MasterRuangan WHERE KodeRuangan = @k", new { k = l.KodeRuangan!.Trim() })));
            if (tset.Count > 1) return Bad("Barang titipan dan non-titipan tidak boleh dicampur dalam satu dokumen");
            var roomTitipan = tset.Single();   // sifat barang dokumen ini
            if (roomTitipan && !srcRoomTitipan) return Bad("Barang titipan hanya ada di ruangan titipan");
            outLines = outLines.Select(l => l with { Titipan = roomTitipan }).ToList();
            if (inLines.Count > 0)
            {
                var (rerr2, inRoomTitipan) = await Helpers.CekRuangan(db, req.WhsCode, inLines.Select(l => l.KodeRuangan), "tujuan");
                if (rerr2 is not null) return Bad(rerr2);
                if (roomTitipan && !inRoomTitipan) return Bad("Barang titipan hanya boleh di ruangan titipan");
                inLines = inLines.Select(l => l with { Titipan = roomTitipan }).ToList();
            }
            if (jenis != "OB" && roomTitipan) return Bad("KR dan RP tidak boleh untuk barang titipan");
            var cont = (req.ContainerNo ?? "").Replace(" ", "").ToUpperInvariant();
            // Saldo per BL (barang titipan tanpa BL): setiap palet keluar wajib punya BL sumber; stok dicek per item + ruangan + BL + container + sifat barang
            if (roomTitipan)
            {
                outLines = outLines.Select(l => l with { NoBL = null }).ToList();
                inLines = inLines.Select(l => l with { NoBL = null }).ToList();
            }
            else if (outLines.Any(l => string.IsNullOrWhiteSpace(l.NoBL))) return Bad("Pilih BL sumber untuk setiap palet keluar");
            // Lot (QR): aplikasi lama tanpa lot -> dipakai otomatis bila stok sumbernya hanya satu lot
            for (var i = 0; i < outLines.Count; i++)
            {
                var l = outLines[i];
                if (!string.IsNullOrWhiteSpace(l.NoLot)) continue;
                var lots = (await db.QueryAsync<string>(@"SELECT NoLot FROM WHS_Saldo WHERE WhsCode = @w AND ItemCode = @it AND KodeRuangan = @r AND ContainerNo = @c AND NoBL = @bl AND Titipan = @t
                    AND (@pt IS NULL OR PtCode = @pt) AND Kg > 0", new { w = req.WhsCode, it = l.ItemCode, r = l.KodeRuangan!.Trim(), c = cont, bl = (l.NoBL ?? "").Trim(), t = roomTitipan, pt = Helpers.Empty(l.PtCode) })).Distinct().ToList();
                if (lots.Count > 1) return Bad($"{l.ItemCode}: stok ada di beberapa QR / lot · scan QR palet (perbarui aplikasi)");
                if (lots.Count == 1) outLines[i] = l with { NoLot = lots[0] };
            }
            // PT keluar = PT stok sumber (dari SPBB / label QR). Aplikasi lama tanpa PT: dicek tanpa memisah PT.
            foreach (var g in outLines.GroupBy(l => (l.ItemCode, Ruang: l.KodeRuangan!.Trim(), Bl: (l.NoBL ?? "").Trim(), Pt: Helpers.Empty(l.PtCode), Lot: (l.NoLot ?? "").Trim())))
            {
                var stokKg = await db.ExecuteScalarAsync<decimal?>("SELECT SUM(Kg) FROM WHS_Saldo WHERE WhsCode = @w AND ItemCode = @i AND KodeRuangan = @r AND ContainerNo = @c AND NoBL = @bl AND Titipan = @t AND (@pt IS NULL OR PtCode = @pt) AND NoLot = @lot",
                    new { w = req.WhsCode, i = g.Key.ItemCode, r = g.Key.Ruang, c = cont, bl = g.Key.Bl, t = roomTitipan, pt = g.Key.Pt, lot = g.Key.Lot }) ?? 0;
                var keluar = g.Sum(l => l.Qty);
                if (keluar > stokKg + 0.01m) return Bad($"{g.Key.ItemCode} ruangan {g.Key.Ruang}{(roomTitipan ? " (titipan)" : $" BL {g.Key.Bl}")}: keluar {keluar:N0} kg melebihi stok {stokKg:N0} kg");
            }
            // Item masuk KR/RP wajib membawa BL sumber: BL palet keluar (satu BL -> otomatis; beberapa BL -> krani memilih per item)
            if (inLines.Count > 0 && !roomTitipan)
            {
                var bls = outLines.Select(l => l.NoBL!.Trim()).Distinct().ToList();
                inLines = inLines.Select(l => string.IsNullOrWhiteSpace(l.NoBL) && bls.Count == 1 ? l with { NoBL = bls[0] } : l).ToList();
                if (inLines.Any(l => string.IsNullOrWhiteSpace(l.NoBL))) return Bad("Pilih BL sumber untuk setiap item masuk");
                if (bls.Count > 0 && inLines.Any(l => !bls.Contains(l.NoBL!.Trim())))
                    return Bad(jenis == "RP" ? "Hasil Repacking wajib membawa BL sumber (BL palet yang di-repack)" : "BL item masuk harus salah satu BL palet keluar");
            }
            // PT: baris keluar (sumber / koreksi minus) = PT stok sumber. RP: hasil & scrap = PT sumber (dipilih krani bila sumber campur PT).
            // KR: item masuk = koreksi plus -> PT diisi Admin di CMS (satu-satunya PT yang diisi Admin).
            var ptSumber = outLines.Select(l => Helpers.Empty(l.PtCode)).Where(p => p is not null).Distinct().ToList();
            if (jenis == "RP")
            {
                for (var i = 0; i < inLines.Count; i++)
                {
                    var l = inLines[i];
                    var p = Helpers.Empty(l.PtCode);
                    if (p is null)
                    {
                        if (ptSumber.Count > 1) return Bad($"{l.ItemCode}: palet sumber dari beberapa PT · pilih sumber BL & PT untuk hasil/scrap");
                        inLines[i] = l with { PtCode = ptSumber.FirstOrDefault() };
                    }
                    else if (ptSumber.Count > 0 && !ptSumber.Contains(p)) return Bad($"{l.ItemCode}: PT {p} bukan PT palet sumber");
                }
            }
            else inLines = inLines.Select(l => l with { PtCode = null }).ToList();
            if (jenis == "RP")
            {
                // Neraca berat: SUMBER = HASIL + SCRAP (selisih dibatasi REPACK_WARN_PCT)
                var src = outLines.Sum(l => l.Qty); var hasil = inLines.Sum(l => l.Qty);
                if (nHasil == 0) return Bad("Repacking harus punya item hasil");
                selisih = src <= 0 ? 0 : Math.Round(Math.Abs(src - hasil) / src * 100, 2);
                var lim = await db.ExecuteScalarAsync<decimal?>("SELECT Nilai FROM WHS_Setup WHERE Kode = 'REPACK_WARN_PCT'") ?? 2m;
                if (selisih > lim) return Bad($"Selisih berat Repacking {selisih:N2}% melebihi batas {lim:N0}% · periksa timbangan");
            }
            var trxCode = isTitipan.Value || roomTitipan ? "BT" : jenis;
            var objType = jenis == "OB" ? "6710" : "6720";
            var lines = outLines.Select(l => (l, -1)).Concat(inLines.Select(l => (l, 1))).ToList();
            var saved = await SaveDoc(db, u, objType, trxCode, req.WhsCode, req.NoMobil ?? "", req.ContainerNo, req.DocDate, lines);
            if (jenis == "RP")
                // Peran baris: urutan simpan = sumber, hasil, scrap
                await db.ExecuteAsync(@"UPDATE KRN1 SET Peran = CASE WHEN LineNum < @a THEN 'SUMBER' WHEN LineNum < @b THEN 'HASIL' ELSE 'SCRAP' END
                    WHERE ObjType = @o AND DocEntry = @d", new { a = outLines.Count, b = outLines.Count + nHasil, o = saved.ObjType, d = saved.DocEntry });
            if (jenis != "OB")
                await db.ExecuteAsync("UPDATE OKRN SET AlasanKode = @a, Catatan = @c, SelisihPersen = @s WHERE ObjType = @o AND DocEntry = @d",
                    new { a = Helpers.Empty(req.AlasanKode), c = Helpers.Empty(req.Catatan), s = selisih, o = saved.ObjType, d = saved.DocEntry });
            await Audit.Safe(db, u, ctx, "CREATE", saved.ObjType, saved.DocEntry, $"{saved.TrxCode} {outLines.Count} keluar / {nHasil} hasil / {inLines.Count - nHasil} scrap");
            return Results.Ok(saved);
        });

        // ---------------------------------------------------------------- Scan palet
        // QR berisi yymmdd-ItemCode-ContainerNo. ItemCode boleh mengandung '-', container tidak.
        api.MapGet("/pallet", async (string qr, string whsCode, ClaimsPrincipal u) =>
        {
            if (qr is null || qr.Length > 80) return Bad("QR tidak valid");
            // QR: yymmdd-itemcode-container[-L<lot>]. Lot = ObjType + DocEntry transaksi masuk (label baru); label lama tanpa lot.
            var parts = qr.Trim().Split('-');
            if (parts.Length < 3 || parts[0].Length != 6 || !parts[0].All(char.IsDigit))
                return Bad("Format QR tidak dikenal (harus yymmdd-itemcode-container)");
            string? lot = null;
            if (parts.Length >= 4 && parts[^1].Length > 1 && parts[^1][0] == 'L' && parts[^1][1..].All(char.IsDigit))
            {
                lot = parts[^1][1..];
                parts = parts[..^1];
            }
            var yymmdd = parts[0];
            var containerNo = parts[^1];
            var itemCode = string.Join('-', parts[1..^1]);

            await using var db = dbf();
            var access = await db.QueryFirstOrDefaultAsync<bool?>(Sql.WarehouseAccess, new { userId = u.UserId(), whsCode });
            if (access is null) return Bad($"Warehouse {whsCode} tidak ada di hak akses Anda");
            var src = await db.QueryFirstOrDefaultAsync<PalletSourceRow>(Sql.PalletSource, new { itemCode, containerNo, yymmdd, bplId = u.BplId(), lot });
            if (src is null) return Results.NotFound(new { message = $"Palet {itemCode} container {containerNo} tidak ditemukan" });
            var stock = await db.QueryFirstAsync<StockRow>(Sql.StockForPallet, new { whsCode, itemCode, containerNo, lot });
            var rooms = (await db.QueryAsync(Sql.StockPerRuangan, new { whsCode, itemCode, containerNo, lot })).ToList();
            // PT mengikuti label QR (dokumen SPBB asal palet): bila ada stok ber-PT itu, sumber dibatasi ke PT tersebut
            if (src.PtCode is not null && rooms.Any(r => (string?)r.ptCode == src.PtCode))
                rooms = rooms.Where(r => (string?)r.ptCode == src.PtCode).ToList();

            decimal kgPerSak = src.Qty2 > 0 ? Math.Round(src.Qty / src.Qty2, 2) : 0;
            decimal sakPerPalet = src.QtyPalet > 0 ? Math.Ceiling(src.Qty2 / src.QtyPalet) : 0;
            return Results.Ok(new
            {
                qr,
                src.ItemCode,
                src.ItemName,
                src.Brand,
                src.Origin,
                containerNo,
                src.InboundDate,
                kgPerSak,
                sakPerPalet,
                stock.StockKg,
                stock.StockSak,
                stock.StockPalet,
                ptQr = src.PtCode,
                noLot = lot,
                rooms,   // stok per ruangan: krani memilih ruangan SUMBER (satu container bisa tersebar di beberapa ruangan)
            });
        });

        // ---------------------------------------------------------------- Label QR
        // Terkunci sampai PT diketahui: PT baris (hasil RP ikut PT sumber) atau PT header diisi Admin (inbound, koreksi plus KR).
        api.MapGet("/labels/{objType}/{docEntry:long}", async (string objType, long docEntry, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            var h = await db.QueryFirstOrDefaultAsync<DocHeaderRow>(Sql.DocHeader, new { objType, docEntry, bplId = u.BplId(), userId = u.UserId() });
            if (h is null) return Results.NotFound(new { message = "Dokumen tidak ditemukan" });
            var rows = (await db.QueryAsync<LabelLineRow>(Sql.LabelLines, new { objType, docEntry })).ToList();
            // barang titipan (BT) milik customer: label tanpa PT, tampilkan nama customer
            if (string.IsNullOrWhiteSpace(h.PtCode) && h.TrxCode != "BT" && rows.Any(x => string.IsNullOrWhiteSpace(x.PtCode)))
                return Results.Json(new { message = "Label belum bisa dicetak: PT belum diisi Admin di CMS" }, statusCode: 409);
            var yymmdd = h.DocDate.ToString("yyMMdd");
            var items = rows.Select(r => new
            {
                r.ItemCode,
                r.ItemName,
                r.Brand,
                r.KodeRuangan,
                packKg = r.Qty2 > 0 ? Math.Round(r.Qty / r.Qty2, 2) : 0,
                sakPerPalet = r.QtyPalet > 0 ? Math.Ceiling(r.Qty2 / r.QtyPalet) : 0,
                qtyPalet = (int)r.QtyPalet,
                r.NoLot,
                ptName = r.PtName ?? r.PtCode ?? h.PtName ?? h.PtCode ?? (h.TrxCode == "BT" ? h.CardName : null),
                qr = $"{yymmdd}-{r.ItemCode}-{h.ContainerNo}" + (string.IsNullOrEmpty(r.NoLot) ? "" : $"-L{r.NoLot}"),
            }).ToList();
            return Results.Ok(new
            {
                h.ObjType,
                h.DocEntry,
                h.DocDate,
                h.ContainerNo,
                ptName = h.PtName ?? h.PtCode ?? items.Select(i => i.ptName).FirstOrDefault(),
                items,
            });
        });

        // ---------------------------------------------------------------- Laporan
        // Saldo item per ruangan + BL (+ container) untuk memilih BL sumber (SPMB)
        api.MapGet("/stok/bl", async (string whs, string itemCode, string? ruangan, bool? titipan, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM USR9 WHERE UserId = @uid AND WhsCode = @whs", new { uid = u.UserId(), whs }) == 0) return Results.Forbid();
            // Sumber stok: ruangan + BL + PT (PT dari SPBB / label QR) + sifat barang
            return Results.Ok(await db.QueryAsync(@"SELECT NULLIF(s.NoBL, '') AS noBL, NULLIF(s.KodeRuangan, '') AS kodeRuangan, s.Titipan AS titipan,
                    NULLIF(s.PtCode, '') AS ptCode, MAX(pc.PrcName) AS ptName, NULLIF(s.NoLot, '') AS noLot, SUM(s.Kg) AS kg, SUM(s.Sak) AS sak, SUM(s.Palet) AS palet,
                    COUNT(DISTINCT NULLIF(s.ContainerNo, '')) AS containers, MIN(s.TglMasuk) AS tglMasuk
                FROM WHS_Saldo s LEFT JOIN OPRC pc ON pc.PrcCode = s.PtCode
                WHERE s.WhsCode = @whs AND s.ItemCode = @itemCode AND (@r IS NULL OR s.KodeRuangan = @r) AND (@t IS NULL OR s.Titipan = @t) AND s.Kg > 0
                GROUP BY s.NoBL, s.KodeRuangan, s.Titipan, s.PtCode, s.NoLot ORDER BY MIN(s.TglMasuk), s.NoBL, s.NoLot", new { whs, itemCode, r = Empty(ruangan), t = titipan }));
        });

        // Item scrap (kode khusus, Repacking)
        api.MapGet("/master/scrap", async () =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync("SELECT s.ItemCode AS itemCode, i.ItemName AS itemName FROM WHS_ItemScrap s JOIN OITM i ON i.ItemCode = s.ItemCode WHERE s.Aktif = 1 ORDER BY s.ItemCode"));
        });

        // Daftar PT (krani memilih PT per baris pada SPMB)
        api.MapGet("/master/pt", async (string? q) =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync("SELECT TOP 500 PrcCode AS code, PrcName AS name FROM OPRC WHERE (PrcCode LIKE @q OR PrcName LIKE @q) AND ISNULL(Active, 'Y') = 'Y' ORDER BY PrcCode", new { q = $"%{(q ?? "").Trim()}%" }));
        });

        api.MapGet("/reports/stock-item", async (string? whsCode, string? ruangan, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.StockPerItem, new { bplId = u.BplId(), userId = u.UserId(), whsCode = Whs(whsCode), state = State(whsCode), ruangan = Empty(ruangan) }));
        });

        // Isi ruangan: titipan vs non-titipan
        api.MapGet("/reports/stock-ruangan", async (string? whsCode, string? ruangan, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.StockPerRuanganReport, new { bplId = u.BplId(), userId = u.UserId(), whsCode = Whs(whsCode), state = State(whsCode), ruangan = Empty(ruangan) }));
        });

        api.MapGet("/reports/stock-container", async (string? whsCode, string? ruangan, string? bl, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            return Results.Ok(await db.QueryAsync(Sql.StockPerContainer, new { bplId = u.BplId(), userId = u.UserId(), whsCode = Whs(whsCode), state = State(whsCode), ruangan = Empty(ruangan), bl = Empty(bl) }));
        });

        // lot: '' = label lama tanpa lot, null = semua lot
        api.MapGet("/reports/stock-card", async (string itemCode, string? whsCode, string? containerNo, string? ruangan, string? bl, string? lot, ClaimsPrincipal u) =>
        {
            await using var db = dbf();
            var rows = (await db.QueryAsync<StockCardRow>(Sql.StockCard,
                new { bplId = u.BplId(), userId = u.UserId(), itemCode, whsCode = Whs(whsCode), state = State(whsCode), containerNo = Empty(containerNo), ruangan = Empty(ruangan), bl = Empty(bl), lot = Empty(lot) })).ToList();
            decimal kg = 0, sak = 0, pal = 0;
            foreach (var r in rows)
            {
                kg += r.Kg; sak += r.Sak; pal += r.Palet;
                r.SaldoKg = kg; r.SaldoSak = sak; r.SaldoPalet = pal;
            }
            return Results.Ok(rows);
        });

        api.MapGet("/reports/kpi", async (DateTime? from, DateTime? to, string? whsCode, ClaimsPrincipal u) =>
        {
            var t = (to ?? DateTime.Today).Date;
            var f = (from ?? t.AddDays(-6)).Date;
            await using var db = dbf();
            object row = await db.QueryFirstAsync(Sql.Kpi,new { bplId = u.BplId(), userId = u.UserId(), from = f, to = t, whsCode = Whs(whsCode), state = State(whsCode) });
            return Results.Ok(row);
        });
    }
}

public static class Helpers
{
    /// Filter laporan: kode gudang, atau "STATE:<kode>" untuk semua gudang di provinsi itu (OWHS.State, nama dari OCST.Name)
    public static string? Whs(string? v) => string.IsNullOrWhiteSpace(v) || v.StartsWith("STATE:") ? null : v.Trim();
    public static string? State(string? v) => v is not null && v.StartsWith("STATE:") && v.Length > 6 ? v[6..].Trim() : null;

    /// Semua stok dan transaksi wajib punya ruangan. Cek: terisi, ada & aktif, milik gudang ini.
    /// Mengembalikan (pesan salah, apakah SEMUA ruangan adalah ruangan titipan). Ruangan titipan boleh berisi barang non-titipan;
    /// barang titipan hanya boleh di ruangan titipan (dicek pemanggil).
    public static async Task<(string? Err, bool Titipan)> CekRuangan(SqlConnection db, string whs, IEnumerable<string?> kodes, string konteks)
    {
        var list = kodes.ToList();
        if (list.Count == 0) return ("Tidak ada baris", false);
        if (list.Any(string.IsNullOrWhiteSpace)) return ($"Pilih ruangan {konteks} untuk setiap baris", false);
        var flags = new HashSet<bool>();
        foreach (var k in list.Select(x => x!.Trim()).Distinct())
        {
            var r = await db.QueryFirstOrDefaultAsync<(string WhsCode, bool Titipan)?>("SELECT WhsCode, Titipan FROM WHS_MasterRuangan WHERE KodeRuangan = @k AND Aktif = 1", new { k });
            if (r is null) return ($"Ruangan {k} tidak ditemukan atau nonaktif", false);
            if (r.Value.WhsCode != whs) return ($"Ruangan {k} bukan milik gudang {whs}", false);
            flags.Add(r.Value.Titipan);
        }
        return (null, flags.All(f => f));
    }

    public static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static readonly Regex Container = new(@"^[A-Z]{4}\d{7}$", RegexOptions.Compiled);
    static readonly Regex Plate = new(@"^[A-Z0-9 \-]{1,20}$", RegexOptions.Compiled);

    public static string? ValidateHeader(string noMobil, string? containerNo, int lineCount, bool mobilRequired = true)
    {
        var mobil = (noMobil ?? "").Trim().ToUpperInvariant();
        if (mobilRequired && mobil.Length == 0) return "No. mobil wajib diisi";
        if (mobil.Length > 0 && !Plate.IsMatch(mobil)) return "No. mobil hanya huruf/angka, maksimal 20 karakter";
        var cont = (containerNo ?? "").Replace(" ", "").ToUpperInvariant();
        if (cont.Length > 0 && !Container.IsMatch(cont)) return "Format kontainer: 4 huruf + 7 angka";
        if (lineCount > 200) return "Maksimal 200 baris per dokumen";
        return null;
    }

    public static string? ValidateLines(List<DocLine> lines)
    {
        foreach (var l in lines)
        {
            if (string.IsNullOrWhiteSpace(l.ItemCode) || l.ItemCode.Length > 50) return "Item code wajib diisi (maks. 50 karakter)";
            if ((l.Brand?.Length ?? 0) > 100 || (l.Origin?.Length ?? 0) > 100 || (l.Uom?.Length ?? 0) > 10) return $"Brand/Origin/UOM {l.ItemCode} terlalu panjang";
            if (l.Qty > 10_000_000 || l.Qty2 > 1_000_000 || l.QtyPalet > 10_000) return $"Qty {l.ItemCode} tidak wajar";
            if (l.Qty <= 0) return $"Qty KG {l.ItemCode} harus lebih dari 0";
            if (l.Qty2 < 0 || l.QtyPalet < 0) return $"Qty sak / palet {l.ItemCode} tidak boleh minus";
        }
        return null;
    }

    public static async Task<SavedDoc> SaveDoc(
        SqlConnection db, ClaimsPrincipal u, string objType, string trxCode, string whsCode, string noMobil,
        string? containerNo, DateTime? docDate, List<(DocLine line, int flag)> lines)
    {
        // Tanggal dokumen hanya boleh hari ini s/d 3 hari ke belakang (cegah backdate / tanggal ekstrem)
        var date = (docDate ?? DateTime.Today).Date;
        if (date > DateTime.Today || date < DateTime.Today.AddDays(-3)) date = DateTime.Today;
        var cont = string.IsNullOrWhiteSpace(containerNo) ? null : containerNo.Replace(" ", "").ToUpperInvariant();

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var p = new DynamicParameters();
            p.Add("@ObjType", objType);
            p.Add("@DocDate", date, DbType.Date);
            p.Add("@DocEntry", dbType: DbType.Int64, direction: ParameterDirection.Output);
            await db.ExecuteAsync(Sql.NextDocEntry, p, tx, commandType: CommandType.StoredProcedure);
            var docEntry = p.Get<long>("@DocEntry");

            await db.ExecuteAsync(Sql.InsertHeader, new
            {
                objType,
                docEntry,
                docDate = date,
                bplId = int.Parse(u.FindFirstValue("bpl")!),
                whsCode,
                userId = int.Parse(u.FindFirstValue("uid")!),
                trxCode,
                noMobil = noMobil.Trim().ToUpperInvariant(),
                containerNo = cont,
            }, tx);

            var lineNum = 0;
            foreach (var (l, flag) in lines)
            {
                await db.ExecuteAsync(Sql.InsertLine, new
                {
                    objType,
                    docEntry,
                    lineNum = lineNum++,
                    itemCode = l.ItemCode.Trim(),
                    uom = l.Uom ?? "KG",
                    brand = l.Brand,
                    origin = l.Origin,
                    qty = l.Qty,
                    qty2 = l.Qty2,
                    qtyPalet = l.QtyPalet,
                    flag,
                    ruang = Helpers.Empty(l.KodeRuangan),
                    bl = Helpers.Empty(l.NoBL),
                    tit = l.Titipan ?? false,
                    pt = Helpers.Empty(l.PtCode),
                    lot = flag == 1 ? null : Helpers.Empty(l.NoLot),   // masuk tanpa rencana: lot = dokumen ini
                }, tx);
            }

            await db.ExecuteAsync(Sql.UpdateTotals, new { objType, docEntry }, tx);
            await tx.CommitAsync();
            return new SavedDoc(objType, docEntry, trxCode);
        }
        catch
        {
            try { await tx.RollbackAsync(); } catch { /* koneksi putus: error asli tetap dilempar */ }
            throw;
        }
    }

}
