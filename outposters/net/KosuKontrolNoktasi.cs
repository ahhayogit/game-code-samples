namespace Outposters.Online.Net
{
    /// <summary>
    /// (2026-10-09 MP aşama 3) KOŞU KONTROL NOKTASI — host göçünde yeni host'un koşuyu kaldığı yerden sürdürmesi için TAKIM/DÜNYA
    /// durumu. Host her faz geçişinde ve laptop/üs değişiminde herkese yayınlar (H2C_KontrolNoktasi 158); her client son kopyayı
    /// <see cref="NetworkSession.SonKontrolNoktasi"/>'nda tutar (oturum kapansa da — göç oturum kapandıktan SONRA başlar).
    /// Oyuncu başına durum (silah/kademe/perk) burada DEĞİL: her oyuncunun kendi karakter paketi (Gameplay KarakterPaketiSistemi).
    ///
    /// Devam anlamı: <see cref="dalga"/> 1-tabanlı. Dalga savaşı sırasında → o dalga BAŞTAN. <see cref="araDalgada"/> = dalga
    /// temizlendi, dalga arası (kısaltılmış scavenge + laptop kapısı, sonra dalga+1). <see cref="bossKapisi"/> = dalga temizlendi,
    /// boss kapısı açıktı → boss kapısından (geliş sinematiğiyle) yeniden.
    /// </summary>
    public sealed class KosuKontrolNoktasi
    {
        public const int KademeSayisi = 7;

        public ulong runId;
        public int dalga;                // 1-tabanlı
        public bool araDalgada;
        public bool bossKapisi;
        public bool araBossYenilmedi;    // takvimdeki bir ara boss yenilmeden geçildi ("dört boss" zafer iddiası düşer)
        public bool laptopAlindi;        // araDalgada: bu pencerenin laptop'u zaten indirildi (devamda yeni hedef silahlanmasın)
        public bool dusukGuc;            // (2026-10-11) yaşayan üs: üs düşük güçteydi (histerezis bandında can tek başına belirleyemez) — bayrak bit 16
        public int evrimTeklif;          // (2026-10-11 Evrim) koşuda yenilen ara boss = verilen evrim teklifi sayısı (0..3) — bayrak bit 5-6 (boyut değişmez)
        public bool evrimBuDalga;        // (2026-10-11 Evrim, fixer) son teklif BU dalganın (dalga) ara boss'undan — bayrak bit 7: yeniden oynanan kapı ikinci teklif saymaz
        public float usCani01;
        public int claims;
        public readonly byte[] kademeler = new byte[KademeSayisi];
        public int altin;
        public byte zorluk;              // (2026-10-11 Zorluk) koşu kademesi (0 Normal … 4 Kıyamet) — göçte yeni host bununla sürdürür (SON bayt)

        public void Yaz(NetWriter w)
        {
            w.ULong(runId);
            w.Byte((byte)UnityEngine.Mathf.Clamp(dalga, 0, 255));
            byte b = 0;
            if (araDalgada) b |= 1;
            if (bossKapisi) b |= 2;
            if (araBossYenilmedi) b |= 4;
            if (laptopAlindi) b |= 8;
            if (dusukGuc) b |= 16;   // (2026-10-11) boyut değişmez
            b |= (byte)((UnityEngine.Mathf.Clamp(evrimTeklif, 0, 3) & 3) << 5);   // (2026-10-11 Evrim) bit 5-6
            if (evrimBuDalga) b |= 128;                                              // (2026-10-11 Evrim, fixer) bit 7 — bayt DOLU
            w.Byte(b);
            w.Float(usCani01);
            w.Byte((byte)UnityEngine.Mathf.Clamp(claims, 0, 255));
            for (int i = 0; i < KademeSayisi; i++) w.Byte(kademeler[i]);
            w.Int(altin);
            w.Byte(zorluk);          // (2026-10-11 Zorluk, v25) sona eklendi
        }

        public static KosuKontrolNoktasi Oku(NetReader r)
        {
            var k = new KosuKontrolNoktasi { runId = r.ULong(), dalga = r.Byte() };
            byte b = r.Byte();
            k.araDalgada = (b & 1) != 0;
            k.bossKapisi = (b & 2) != 0;
            k.araBossYenilmedi = (b & 4) != 0;
            k.laptopAlindi = (b & 8) != 0;
            k.dusukGuc = (b & 16) != 0;
            k.evrimTeklif = (b >> 5) & 3;   // (2026-10-11 Evrim)
            k.evrimBuDalga = (b & 128) != 0; // (2026-10-11 Evrim, fixer)
            k.usCani01 = r.Float();
            k.claims = r.Byte();
            for (int i = 0; i < KademeSayisi; i++) k.kademeler[i] = r.Byte();
            k.altin = r.Int();
            k.zorluk = r.Byte();     // (2026-10-11 Zorluk, v25)
            return r.Overflowed ? null : k;
        }

        public override string ToString() =>
            $"dalga {dalga}{(araDalgada ? " (ara)" : "")}{(bossKapisi ? " (boss kapısı)" : "")} üs %{usCani01 * 100f:0}{(dusukGuc ? " (düşük güç)" : "")} claim {claims} altın {altin}";
    }
}
