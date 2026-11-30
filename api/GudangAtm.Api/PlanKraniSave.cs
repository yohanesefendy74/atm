using System.Data;
using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace GudangAtm.Api;

public record TerimaLine(int PlanLine, decimal Qty, decimal Qty2, decimal QtyPalet, string? Brand, string? KodeRuangan, string? PtCode = null, string? NoBL = null, string? NoLot = null,
    string? ItemCode = null);   // SPBB titipan (tanpa item di rencana): PlanLine 0 + ItemCode -> baris rencana dibuat saat diterima
public record TerimaReq(long? RegId, DateTime? DocDate, List<TerimaLine> Lines, long? SesiId = null, string? NoMobilAktual = null, string? Catatan = null);

/// Krani menyimpan penerimaan (SPBB) / pengiriman (SPMB) terhadap dokumen rencana. Satu simpan = satu OKRN (penerimaan ke-N).
public static class PlanKraniSave
{
    static IResult Bad(string m) => Results.BadRequest(new { message = m });

    public static void MapPlanKraniSave(this RouteGroupBuilder api, Func<SqlConnection> dbf)
    {
        api.MapPost("/plan/{id:long}/simpan", async (long id, TerimaReq r, ClaimsPrincipal u, HttpContext ctx) =>
        {
            if (r.Lines is null || r.Lines.Count == 0) return Bad("Belum ada baris yang diisi");
            if (r.Lines.Any(l => l.Qty <= 0 || l.Qty > 10_000_000 || l.Qty2 < 0 || l.QtyPalet < 0)) return Bad("Qty tidak valid");
            // SPMB: krani memilih PT per baris (boleh campur) -> satu baris dokumen boleh dipecah per PT / ruangan
            // Satu SPBB / SPMB boleh lebih dari 1 ruangan: baris rencana yang sama boleh dipecah per ruangan / PT / BL / lot
            if (r.Lines.GroupBy(l => (l.PlanLine, Pt: (l.PtCode ?? "").Trim(), R: (l.KodeRuangan ?? "").Trim(), Bl: (l.NoBL ?? "").Trim(), Lot: (l.NoLot ?? "").Trim())).Any(g => g.Count() > 1)) return Bad("Baris dokumen dobel (item + ruangan + PT + BL + lot sama) · gabungkan qty");
            await using var db = dbf();
            await db.OpenAsync();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable);
            try
            {
                var p = await db.QueryFirstOrDefaultAsync<(long PlanId, string PlanNo, string Jenis, string WhsCode, string Status, string? KodeRuangan, bool? Titipan, string? PtCode, string BaseType)?>(
                    @"SELECT p.PlanId, p.PlanNo, p.Jenis, p.WhsCode, p.Status, p.KodeRuangan, CAST(COALESCE(p.Titipan, rm.Titipan, 0) AS BIT) AS Titipan, p.U_IDU_Kode_PT AS PtCode, p.BaseType
                      FROM WHS_Plan p WITH (UPDLOCK) JOIN WHS_PlanKrani k ON k.PlanId = p.PlanId AND k.UserId = @uid
                      LEFT JOIN WHS_MasterRuangan rm ON rm.KodeRuangan = p.KodeRuangan WHERE p.PlanId = @id", new { id, uid = u.UserId() }, tx);
                if (p is null) return Results.NotFound(new { message = "Dokumen tidak ditemukan atau bukan tugas Anda" });
                var pl = p.Value;
                if (pl.Status is not ("Terbit" or "Proses" or "Partial")) return Bad($"Dokumen berstatus {pl.Status} · tidak bisa diinput");
                if (pl.Jenis is not ("SPBB" or "SPMB")) return Bad("Jenis dokumen tidak dikenal");

                string noMobil = "", cont = "";
                long? regId = r.RegId, sesiId = null;
                if (pl.Jenis == "SPBB")
                {
                    // Bongkar kontainer: input krani terhadap kontainer di dock (truk pembawa mungkin sudah keluar)
                    if (r.SesiId is null) return Bad("Pilih kontainer yang sedang dibongkar");
                    var ks = await db.QueryFirstOrDefaultAsync<(long? PlanId, string Status, string ContainerNo, string? Plat1, long? RegId1)?>(
                        "SELECT PlanId, Status, ContainerNo, Plat1, RegId1 FROM WHS_KontainerSesi WHERE SesiId = @s", new { s = r.SesiId }, tx);
                    if (ks is null) return Bad("Kontainer tidak ditemukan");
                    if (ks.Value.PlanId != id) return Bad("Kontainer ini terdaftar untuk dokumen lain");
                    if (ks.Value.Status is not ("ISI_MASUK" or "DI_DOCK")) return Bad("Kontainer sudah selesai dibongkar");
                    noMobil = ks.Value.Plat1 ?? ""; cont = ks.Value.ContainerNo; regId = ks.Value.RegId1; sesiId = r.SesiId;
                }
                else if (r.RegId is not null)
                {
                    var k = await db.QueryFirstOrDefaultAsync<(long? PlanId, string NoPolisi, string? ContainerNo, string Status)?>("SELECT PlanId, NoPolisi, ContainerNo, Status FROM WHS_Kendaraan WHERE RegId = @r", new { r = r.RegId }, tx);
                    if (k is null || k.Value.Status != "Di dalam") return Bad("Kendaraan tidak di dalam gudang");
                    if (k.Value.PlanId != id) return Bad("Kendaraan ini terdaftar untuk dokumen lain");
                    noMobil = k.Value.NoPolisi; cont = k.Value.ContainerNo ?? "";
                    if (await db.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM KRN1 d JOIN OKRN h ON h.ObjType = d.ObjType AND h.DocEntry = d.DocEntry
                            WHERE d.CrossDockRegId = @r AND h.PlanId = @id", new { r = r.RegId, id }, tx) > 0)
                        return Bad("SPMB ini berisi muat langsung dari SPBB · stok gudang dimuat di SPMB lain setelah truk ditimbang");
                }
                else return Bad("Pilih kendaraan yang sedang memuat");

                // SPBB titipan: item tidak ada di rencana -> krani mengisi item; baris rencana dibuat / ditambah qty-nya sesuai yang diterima
                var tt = pl.Jenis == "SPBB" && pl.BaseType == "TT";
                if (r.Lines.Any(l => l.PlanLine <= 0) && !tt) return Bad("Item di luar rencana hanya untuk SPBB titipan");
                if (tt)
                {
                    var lotTt = pl.PlanNo["SPBB/".Length..].Replace("/", "");
                    var ada = (await db.QueryAsync<(int PlanLine, string ItemCode, decimal QtyPlan, decimal QtyDone)>(
                        "SELECT PlanLine, ItemCode, QtyPlan, QtyDone FROM WHS_Plan1 WITH (UPDLOCK) WHERE PlanId = @id", new { id }, tx)).ToList();
                    var baru = new List<TerimaLine>();
                    foreach (var g in r.Lines.GroupBy(l => l.PlanLine > 0 ? ada.FirstOrDefault(a => a.PlanLine == l.PlanLine).ItemCode ?? "" : (l.ItemCode ?? "").Trim().ToUpperInvariant()))
                    {
                        var item = g.Key;
                        if (item == "") return Bad("Pilih item yang diterima");
                        var name = await db.ExecuteScalarAsync<string?>("SELECT ItemName FROM OITM WHERE ItemCode = @item", new { item }, tx);
                        if (name is null) return Bad($"Item {item} tidak ada di master item");
                        var line = ada.FirstOrDefault(a => a.ItemCode == item);
                        var qty = g.Sum(x => x.Qty);
                        if (line.ItemCode is null)
                        {
                            var no = (ada.Count == 0 ? 0 : ada.Max(a => a.PlanLine)) + 1;
                            await db.ExecuteAsync(@"INSERT WHS_Plan1 (PlanId, PlanLine, BaseType, BaseDocEntry, BaseLineNum, ItemCode, Dscription, QtyBase, OpenQtyBase, QtyPlan, Qty2Plan, KodeRuangan, NoLot)
                                VALUES (@id, @no, 'TT', 0, @no, @item, @name, @q, @q, @q, @q2, @room, @lot)",
                                new { id, no, item, name, q = qty, q2 = g.Sum(x => x.Qty2), room = g.First().KodeRuangan ?? pl.KodeRuangan, lot = lotTt }, tx);
                            line = (no, item, qty, 0);
                            ada.Add(line);
                        }
                        else if (line.QtyPlan - line.QtyDone < qty)
                            await db.ExecuteAsync("UPDATE WHS_Plan1 SET QtyPlan = QtyDone + @q, QtyBase = QtyDone + @q, OpenQtyBase = QtyDone + @q WHERE PlanId = @id AND PlanLine = @pl",
                                new { id, q = qty, pl = line.PlanLine }, tx);
                        baru.AddRange(g.Select(x => x with { PlanLine = line.PlanLine, ItemCode = item }));
                    }
                    r = r with { Lines = baru };
                    if (r.Lines.GroupBy(l => (l.PlanLine, R: (l.KodeRuangan ?? "").Trim())).Any(x => x.Count() > 1)) return Bad("Item yang sama ke ruangan yang sama dobel · gabungkan qty");
                }

                var plan1 = (await db.QueryAsync<(int PlanLine, string ItemCode, string? Dscription, string? ContainerNo, string? BrandName, decimal QtyPlan, decimal QtyDone, string? PaletCode, string? KodeRuangan, string? Size, string? Type, string? Crop, string? NoBL, string? NoLot)>(
                    "SELECT PlanLine, ItemCode, Dscription, ContainerNo, BrandName, QtyPlan, QtyDone, PaletCode, KodeRuangan, Size, [Type], Crop, NoBL, NoLot FROM WHS_Plan1 WITH (UPDLOCK) WHERE PlanId = @id", new { id }, tx)).ToDictionary(x => x.PlanLine);
                foreach (var g in r.Lines.GroupBy(l => l.PlanLine))
                {
                    if (!plan1.TryGetValue(g.Key, out var pg)) return Bad($"Baris {g.Key} tidak ada di dokumen");
                    var sisaG = pg.QtyPlan - pg.QtyDone;
                    if (g.Sum(x => x.Qty) > sisaG + 0.0001m) return Bad($"{pg.ItemCode}: qty {g.Sum(x => x.Qty):N0} melebihi sisa dokumen {sisaG:N0} kg");
                }
                var ptCache = new Dictionary<string, bool>();
                foreach (var l in r.Lines)
                {
                    var pr = plan1[l.PlanLine];
                    if (pl.Jenis == "SPMB")
                    {
                        // PT tidak dipilih krani: mengikuti PT stok sumber (dari SPBB / label QR) yang dipilih bersama ruangan & BL
                        var ptc = (l.PtCode ?? "").Trim();
                        // barang titipan milik customer: stok tanpa PT
                        if (ptc == "" && pl.Titipan != true) return Bad($"{pr.ItemCode}: pilih sumber stok (ruangan, BL & PT) atau scan QR palet");
                        if (ptc != "")
                        {
                            if (!ptCache.TryGetValue(ptc, out var ok)) ptCache[ptc] = ok = await db.ExecuteScalarAsync<int>(Sql.PtExists, new { ptCode = ptc }, tx) > 0;
                            if (!ok) return Bad($"PT {ptc} tidak ada di OPRC");
                        }
                        if (pl.Titipan != true && string.IsNullOrWhiteSpace(l.NoBL)) return Bad($"{pr.ItemCode}: pilih BL sumber stok");
                    }
                    var ruang = l.KodeRuangan ?? pr.KodeRuangan ?? pl.KodeRuangan;
                    if (ruang is null) return Bad(pl.Jenis == "SPBB" ? $"{pr.ItemCode}: pilih ruangan tujuan" : $"{pr.ItemCode}: pilih ruangan sumber");
                    if (ruang is not null)
                    {
                        var rt = await db.QueryFirstOrDefaultAsync<(bool Titipan, string WhsCode)?>("SELECT Titipan, WhsCode FROM WHS_MasterRuangan WHERE KodeRuangan = @k AND Aktif = 1", new { k = ruang }, tx);
                        if (rt is null) return Bad($"Ruangan {ruang} tidak ditemukan atau nonaktif");
                        if (rt.Value.WhsCode != pl.WhsCode) return Bad($"Ruangan {ruang} bukan milik gudang {pl.WhsCode}");
                        // Ruangan titipan boleh untuk barang non-titipan; barang titipan wajib di ruangan titipan
                        if (pl.Titipan == true && !rt.Value.Titipan) return Bad($"Ruangan {ruang} bukan ruangan titipan · barang titipan hanya boleh di ruangan titipan");
                    }
                }
                if (pl.Jenis == "SPBB" && string.IsNullOrWhiteSpace(pl.PtCode) == false) { /* PT terisi dari dokumen */ }

                if (pl.Jenis == "SPMB")
                    foreach (var g in r.Lines.GroupBy(l => (plan1[l.PlanLine].ItemCode, R: (l.KodeRuangan ?? plan1[l.PlanLine].KodeRuangan ?? pl.KodeRuangan ?? "").Trim(), Bl: pl.Titipan == true ? "" : l.NoBL!.Trim(), Pt: (l.PtCode ?? "").Trim(), Lot: Helpers.Empty(l.NoLot))))
                    {
                        // Lot (QR) dari sumber stok; aplikasi lama tanpa lot: dicek tanpa memisah lot
                        var stok = await db.ExecuteScalarAsync<decimal?>("SELECT SUM(Kg) FROM WHS_Saldo WHERE WhsCode = @w AND ItemCode = @i AND KodeRuangan = @r AND NoBL = @bl AND Titipan = @t AND PtCode = @pt AND (@lot IS NULL OR NoLot = @lot)",
                            new { w = pl.WhsCode, i = g.Key.ItemCode, r = g.Key.R, bl = g.Key.Bl, t = pl.Titipan == true, pt = g.Key.Pt, lot = g.Key.Lot }, tx) ?? 0;
                        if (g.Sum(x => x.Qty) > stok + 0.01m) return Bad($"{g.Key.ItemCode} ruangan {g.Key.R} BL {g.Key.Bl} PT {g.Key.Pt}: muat {g.Sum(x => x.Qty):N0} kg melebihi stok {stok:N0} kg");
                    }

                var date = (r.DocDate ?? DateTime.Today).Date;
                if (date > DateTime.Today || date < DateTime.Today.AddDays(-3)) date = DateTime.Today;
                var objType = pl.Jenis == "SPBB" ? "6730" : "6710";
                var flag = pl.Jenis == "SPBB" ? 1 : -1;
                var trx = (pl.Titipan ?? false) ? "BT" : pl.Jenis == "SPBB" ? "IB" : "OB";

                // Satu simpan = satu dokumen. SPMB: PT di detail (KRN1.U_IDU_Kode_PT), dipilih krani per baris, boleh campur.
                var docs = new List<object>(); var ke = 0;
                foreach (var grp in r.Lines.GroupBy(_ => ""))
                {
                    var dp = new DynamicParameters();
                    dp.Add("@ObjType", objType); dp.Add("@DocDate", date, DbType.Date);
                    dp.Add("@DocEntry", dbType: DbType.Int64, direction: ParameterDirection.Output);
                    await db.ExecuteAsync(Sql.NextDocEntry, dp, tx, commandType: CommandType.StoredProcedure);
                    var docEntry = dp.Get<long>("@DocEntry");
                    await db.ExecuteAsync(Sql.InsertHeader, new { objType, docEntry, docDate = date, bplId = u.BplId(), whsCode = pl.WhsCode, userId = u.UserId(), trxCode = trx, noMobil, containerNo = string.IsNullOrEmpty(cont) ? null : cont }, tx);
                    ke = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(PenerimaanKe), 0) + 1 FROM OKRN WHERE PlanId = @id", new { id }, tx);
                    await db.ExecuteAsync("UPDATE OKRN SET PlanId = @id, PenerimaanKe = @ke, RegId = @reg, SesiId = @sesi WHERE ObjType = @objType AND DocEntry = @docEntry", new { id, ke, reg = regId, sesi = sesiId, objType, docEntry }, tx);
                    // Data dari SPBB/SPMB ikut ke dokumen krani supaya Admin tinggal mengecek & memposting stok di CMS
                    await db.ExecuteAsync(@"UPDATE h SET U_IDU_Kode_PT = COALESCE(@ptLine, p.U_IDU_Kode_PT), cardcode = COALESCE(NULLIF(p.CardCodeTitipan, ''), p.CardCode),
                            NumAtCard = LEFT(d.NumAtCard, COL_LENGTH('OKRN', 'NumAtCard')),
                        U_NoBL = CASE WHEN p.Jenis = 'SPBB' THEN LEFT((SELECT TOP 1 NoBL FROM WHS_Plan1 WHERE PlanId = @id AND NoBL IS NOT NULL ORDER BY PlanLine), COL_LENGTH('OKRN', 'U_NoBL')) ELSE h.U_NoBL END,
                        BaseType = d.BaseType, BaseDocEntry = d.BaseDocEntry, BaseDocNum = d.BaseDocNum
                        FROM OKRN h JOIN WHS_Plan p ON p.PlanId = @id
                        OUTER APPLY (SELECT TOP 1 BaseType, BaseDocEntry, BaseDocNum, NumAtCard FROM WHS_PlanDoc WHERE PlanId = @id ORDER BY BaseDocEntry) d
                        WHERE h.ObjType = @objType AND h.DocEntry = @docEntry", new { id, objType, docEntry, ptLine = (string?)null }, tx);

                    var lineNum = 0;
                    // Krani mencatat bila no. mobil di lapangan berbeda dari registrasi; Admin mengoreksi di CMS
                    var nmk = string.IsNullOrWhiteSpace(r.NoMobilAktual) ? null : KendaraanEndpoints.FormatPlat(KendaraanEndpoints.NormPlat(r.NoMobilAktual));
                    var cat = string.IsNullOrWhiteSpace(r.Catatan) ? null : r.Catatan.Trim();
                    if (nmk is { Length: > 20 } || cat is { Length: > 300 }) return Bad("Catatan / no. mobil terlalu panjang");
                    if (nmk is not null || cat is not null)
                        await db.ExecuteAsync("UPDATE OKRN SET NoMobilKrani = @nmk, CatatanKrani = @cat WHERE ObjType = @objType AND DocEntry = @docEntry",
                            new { nmk, cat = cat ?? (nmk is null ? null : $"No. mobil berbeda: {nmk}"), objType, docEntry }, tx);
                    foreach (var l in grp)
                    {
                        var pr = plan1[l.PlanLine];
                        var ruang = l.KodeRuangan ?? pr.KodeRuangan ?? pl.KodeRuangan;
                        var brand = Helpers.Empty(l.Brand) ?? pr.BrandName;
                        await db.ExecuteAsync(Sql.InsertLine, new { objType, docEntry, lineNum, itemCode = pr.ItemCode, uom = "KG", brand, origin = (string?)null, qty = l.Qty, qty2 = l.Qty2, qtyPalet = l.QtyPalet, flag, ruang, bl = pl.Titipan == true ? null : pl.Jenis == "SPMB" ? l.NoBL!.Trim() : pr.NoBL, tit = pl.Titipan == true, pt = (string?)null, lot = pl.Jenis == "SPBB" ? pr.NoLot : Helpers.Empty(l.NoLot) }, tx);
                        await db.ExecuteAsync(@"UPDATE KRN1 SET PlanLine = @pl, ContainerNo = @c, KodeRuangan = @ru, U_IDU_Kode_PT = @ptl, PaletCode = @pc, Size = @sz, [Type] = @ty, Crop = @cr,
                            brand_asli = CASE WHEN @brand IS NOT NULL AND ISNULL(@asli, '') <> @brand THEN @asli END,
                            brand_diubah_oleh = CASE WHEN @brand IS NOT NULL AND ISNULL(@asli, '') <> @brand THEN @uid END,
                            brand_diubah_at = CASE WHEN @brand IS NOT NULL AND ISNULL(@asli, '') <> @brand THEN SYSDATETIME() END
                            WHERE ObjType = @objType AND DocEntry = @docEntry AND LineNum = @lineNum",
                            new { pl = l.PlanLine, c = pr.ContainerNo, ru = ruang, ptl = pl.Jenis == "SPMB" ? Helpers.Empty(l.PtCode?.Trim()) : null, pc = pr.PaletCode, sz = pr.Size, ty = pr.Type, cr = pr.Crop, brand, asli = pr.BrandName, uid = u.UserId(), objType, docEntry, lineNum }, tx);
                        if (brand != pr.BrandName)
                            await db.ExecuteAsync("INSERT WHS_BrandChangeLog (OKRN_DocEntry, LineNum, BrandLama, BrandBaru, ChangedBy) VALUES (@de, @ln, @a, @b, @uid)",
                                new { de = docEntry, ln = lineNum, a = pr.BrandName, b = brand ?? "", uid = u.UserId() }, tx);
                        await db.ExecuteAsync("UPDATE WHS_Plan1 SET QtyDone = QtyDone + @q, Qty2Done = Qty2Done + @q2, PaletDone = PaletDone + @pa WHERE PlanId = @id AND PlanLine = @pl",
                            new { q = l.Qty, q2 = l.Qty2, pa = (int)Math.Ceiling(l.QtyPalet), id, pl = l.PlanLine }, tx);
                        lineNum++;
                    }
                    await db.ExecuteAsync(Sql.UpdateTotals, new { objType, docEntry }, tx);
                    docs.Add(new { objType, docEntry, penerimaanKe = ke });
                }
                var sisaTotal = await db.ExecuteScalarAsync<decimal>("SELECT SUM(QtyPlan - QtyDone) FROM WHS_Plan1 WHERE PlanId = @id", new { id }, tx);
                // SPBB titipan: tidak ada qty rencana -> tetap Proses (bisa beberapa kontainer), Admin menutup di CMS
                var status = tt ? "Proses" : sisaTotal <= 0.0001m ? "Selesai" : "Proses";
                await db.ExecuteAsync("UPDATE WHS_Plan SET Status = @s WHERE PlanId = @id", new { s = status, id }, tx);
                await Audit.Write(db, tx, u, ctx, "PLAN_SIMPAN", objType, null, $"{pl.PlanNo} penerimaan ke-{ke} {r.Lines.Count} baris {docs.Count} dokumen");
                await tx.CommitAsync();
                return Results.Ok(new { objType, docEntry = ((dynamic)docs[0]).docEntry, trxCode = trx, penerimaanKe = ke, status });
            }
            catch (SqlException ex) when (ex.Class == 16)
            {
                try { await tx.RollbackAsync(); } catch { }
                return Bad(ex.Message);
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { }
                throw;
            }
        });
    }
}
