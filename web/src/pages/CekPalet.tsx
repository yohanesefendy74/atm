import { useEffect, useRef, useState, type FormEvent } from 'react';
import { get, type Row } from '../api';
import { useAuth } from '../auth';
import { ErrorBox, Page, SearchSelect, Spinner, fmt, fmtDate, useWarehouses, whsOpts } from '../ui';
import Scanner from './Scanner';

/// Shortcut Scan (bar bawah): scan QR palet untuk melihat STOK per ruangan dan MUTASI (kartu stok) palet tersebut.
/// Hanya melihat; transaksi keluar tetap lewat SPMB / Outbound.
export default function CekPalet() {
  const { user } = useAuth();
  const wh = useWarehouses();
  const [whs, setWhs] = useState('');
  const [armed, setArmed] = useState(true);
  const [manual, setManual] = useState('');
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<unknown>(null);
  const [info, setInfo] = useState<Row | null>(null);
  const [mutasi, setMutasi] = useState<Row[] | null>(null);
  const [semuaLot, setSemuaLot] = useState(false);
  const last = useRef('');

  useEffect(() => {
    if (whs || !wh.data?.length) return;
    setWhs(wh.data.find((w) => w.whsCode === user?.defaultWhs)?.whsCode ?? wh.data[0].whsCode);
  }, [wh.data, whs, user?.defaultWhs]);

  async function cek(qr: string, lotSemua = semuaLot) {
    const q = qr.trim().toUpperCase();
    if (!q || !whs) return;
    last.current = q;
    setBusy(true); setErr(null); setArmed(false);
    try {
      const p = await get<Row>('/api/pallet', { qr: q, whsCode: whs });
      setInfo(p);
      const m = await get<Row[]>('/api/reports/stock-card', {
        itemCode: p.itemCode, whsCode: whs, containerNo: p.containerNo,
        // label baru: mutasi lot itu saja (kecuali "semua lot"); label lama: lot kosong
        lot: lotSemua ? undefined : (p.noLot ?? ''),
      });
      setMutasi(m);
    } catch (e) { setErr(e); setInfo(null); setMutasi(null); }
    finally { setBusy(false); }
  }
  const submit = (e: FormEvent) => { e.preventDefault(); void cek(manual); setManual(''); };
  const lagi = () => { setInfo(null); setMutasi(null); setErr(null); setArmed(true); };

  const rooms: Row[] = (info?.rooms as Row[]) ?? [];
  const mut = [...(mutasi ?? [])].reverse();   // terbaru di atas

  return (
    <Page eyebrow="Scan" title="Cek Stok & Mutasi Palet" accent="ink">
      <div><SearchSelect options={whsOpts(wh.data)} value={whs} onChange={(v) => { setWhs(v); lagi(); }} placeholder="Cari gudang" /></div>
      {!info && (
        <>
          <Scanner armed={armed && !busy && !!whs} onScan={(t) => void cek(t)} message={busy ? 'Membaca…' : 'Arahkan kamera ke QR palet'} />
          <form onSubmit={submit} className="inputrow">
            <input className="input mono grow" value={manual} maxLength={80} onChange={(e) => setManual(e.target.value.toUpperCase())}
              placeholder="Scan / ketik QR palet" aria-label="QR palet" autoFocus />
            <button className="btn auto" type="submit" disabled={busy || !manual.trim() || !whs}>Cek</button>
          </form>
          <p className="hint">Hanya untuk melihat stok & mutasi. Mengeluarkan barang tetap lewat SPMB (menu Tugas / Outbound).</p>
        </>
      )}
      {busy && <Spinner />}
      {err !== null && (
        <div className="stack tight">
          <ErrorBox error={err} />
          <button className="btn small outline" onClick={lagi}>Scan lagi</button>
        </div>
      )}
      {info && (
        <>
          <div className="card stack tight">
            <div className="row"><strong className="mono grow">{info.itemCode}</strong><button className="btn small" onClick={lagi}>Scan lagi</button></div>
            <div>{info.itemName}</div>
            <div className="small muted mono">{info.qr}</div>
            <div className="small">Container <span className="mono">{info.containerNo}</span> · {info.noLot ? <>lot <span className="mono">{info.noLot}</span></> : 'label lama (tanpa lot)'}{info.ptQr ? ` · PT ${info.ptQr}` : ''}</div>
            <div className="small muted">{info.brand ? `${info.brand} · ` : ''}{info.origin ? `${info.origin} · ` : ''}masuk {fmtDate(info.inboundDate)}{Number(info.kgPerSak) > 0 ? ` · ${fmt(info.kgPerSak)} kg/sak` : ''}</div>
          </div>

          <div className="card stack tight">
            <div className="row"><strong className="grow">Stok di {whs}</strong><strong className="mono">{fmt(info.stockKg)} kg</strong></div>
            <div className="small muted">{fmt(info.stockSak)} sak · {fmt(info.stockPalet)} palet</div>
            {rooms.length === 0 && <div className="small">Tidak ada stok untuk palet ini di gudang terpilih.</div>}
            {rooms.map((r, i) => (
              <div key={i} className="row small" style={{ borderTop: '1px solid var(--line)', paddingTop: 6 }}>
                <span className="grow"><span className="mono">{r.kodeRuangan ?? '-'}</span> {r.namaRuangan ?? ''}
                  <span className="muted"> · {r.titipan ? 'TITIPAN' : `BL ${r.noBL ?? '-'}`}{r.ptName || r.ptCode ? ` · PT ${r.ptName ?? r.ptCode}` : ''}{r.noLot ? ` · L${r.noLot}` : ''}</span></span>
                <span className="mono">{fmt(r.stockKg)} kg · {fmt(r.stockSak)} sak</span>
              </div>
            ))}
          </div>

          <div className="card stack tight">
            <div className="row">
              <strong className="grow">Mutasi</strong>
              {info.noLot && (
                <label className="small row"><input type="checkbox" checked={semuaLot} onChange={(e) => { setSemuaLot(e.target.checked); void cek(last.current, e.target.checked); }} /> semua lot container ini</label>
              )}
            </div>
            {mutasi && mutasi.length === 0 && <div className="small">Belum ada mutasi terposting.</div>}
            {mut.map((m, i) => (
              <div key={i} className="row small" style={{ borderTop: '1px solid var(--line)', paddingTop: 6, alignItems: 'flex-start' }}>
                <span className="grow">
                  <strong>{fmtDate(m.docDate)}</strong> <span className="mono">{m.trxCode} {m.docEntry}</span>
                  <div className="muted">{m.kodeRuangan ?? '-'}{m.noBL ? ` · BL ${m.noBL}` : ''}</div>
                </span>
                <span className="num">
                  <span className="mono" style={{ color: Number(m.kg) < 0 ? 'var(--out)' : 'var(--green-text)' }}>{Number(m.kg) > 0 ? '+' : ''}{fmt(m.kg)} kg</span>
                  <div className="muted mono">saldo {fmt(m.saldoKg)}</div>
                </span>
              </div>
            ))}
            <p className="hint">Hanya dokumen yang sudah diposting Admin. Terbaru di atas.</p>
          </div>
        </>
      )}
    </Page>
  );
}
