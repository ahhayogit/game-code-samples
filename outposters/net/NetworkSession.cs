using System;
using System.Collections;
using System.Collections.Generic;
using Outposters.Boot;
using Outposters.Diagnostics;
using UnityEngine;

namespace Outposters.Online.Net
{
    /// <summary>
    /// W2b — GAMEPLAY oturumu (lobby'den ayrı): kim host, kimler oyuncu (netId), sahne başlatma el sıkışması.
    /// SteamBootstrap kurar (aynı GO, DontDestroyOnLoad). Solo oyunda Role=Offline kalır, hiçbir şey yapmaz.
    ///
    /// AKIŞ: host lobby'de START → H2C_StartGame(herkese) + kendi sahnesini yükler → her client sahneyi yükler
    /// → C2H_Hello → host netId atar → H2C_Welcome(ona: kendi netId + mevcut liste) + H2C_PlayerJoined(diğerlerine)
    /// → her tarafta <see cref="PlayerJoined"/> event'i → oyun tarafı (Sandbox NetPlayerBridge) spawn eder.
    ///
    /// Oyun tarafı köprüleri <see cref="Dispatcher"/>'a kendi mesaj tiplerini Register eder (asmdef yönü
    /// Sandbox→Online). GEÇ katılan köprü <see cref="Players"/> listesini OnEnable'da REPLAY etmeli
    /// (sahne yüklenirken kaçan PlayerJoined'lar için).
    ///
    /// DEMO tavizleri (plan §2): client-auth hareket (PlayerState), hasar/kill host'ta (HitClaim). Rejoin YOK.
    /// </summary>
    public sealed class NetworkSession : MonoBehaviour
    {
        public const string GameSceneKey = "Outposters_City";

        /// <summary>N-3 — protokol sürümü. MESAJ FORMATI DEĞİŞEN her commit'te 1 ARTIR (yeni mesaj tipi eklemek
        /// artırmayı gerektirmez; mevcut payload'ların yapısı değişirse gerekir). H2C_StartGame'in başında
        /// gönderilir; uyuşmazsa client sahneyi HİÇ yüklemez, temalı hata gösterir (host 30s barrier
        /// timeout'uyla iptal eder). v2 = 2026-07-30 (karakter kimliği + downed + yetenek relay paketi).
        /// v3 = 2026-07-31 (zombi snapshot'ına status byte'ı + ateş kozmetik relay + grab kilidi).
        /// v4 = 2026-08-11 (PlayerState'e silah byte'ı + zombi snapshot v4: aliveTotal başlığı,
        /// varyant + scale byte'ları + H2C_EnemyDied'a killerId).
        /// v5 = 2026-08-11 (PlayerState'e aim pitch byte'ı + ateş relay'ine endPoint PositionHalf).</summary>
        // v7 (2026-08-26): v6'dan bu yana mesaj kümesi büyüdü (24/25/44/59 ve 92-98 — zombi cue relay'i,
        // knockback, düz zırh kırılması, yetenek dünya sistemleri). Sürüm bayat kalırsa FARKLI mesaj setine
        // sahip iki build el sıkışıp birbirini sessizce yanlış çözer; gate (:321) temiz reddetsin diye artırıldı.
        // v6 (2026-08-14): H2C/C2H_ItemDrop payload'ına kind+mag+reserve eklendi (ammo taşıma + loot rotasyonu)
        // v8 (2026-08-29): C2H_FirePressed/H2C_FireCosmetic payload'ına 1 byte silah loadout index'i eklendi (uzak
        // bazuka kozmetik kopyası artık 15 Hz PlayerState'e değil atış mesajına bağlı) + snapshot tick başına 2 paket
        // (alive > MaxPerPacket) — okuyucu/yazıcı formatı değişti, eski build'ler sürüm kapısında reddedilir.
        // v9 (2026-09-03) NİŞAN/ATEŞ DOĞRULUĞU PAKETİ — ÜÇ payload birden değişti:
        //   • PlayerState: sonuna 1B aimYaw (bakış yaw'ının GÖVDE yaw'ına göre farkı, 0..255 ↔ -180..+180°).
        //     Yatay nişan bugüne dek ağda YOKTU; kabuğun nişan ızgarası İZLEYENİN kamerasından besleniyordu.
        //   • C2H_FirePressed / H2C_FireCosmetic: silah index byte'ının bit7'si artık EL biti (0=sağ, 1=sol);
        //     index 0..126, 127 = bilinmiyor. Byte SAYISI değişmedi ama ANLAMI değişti → sürüm şart.
        //   • C2H/H2C_MeleeSwing: +1B comboStep, +1B süre (×50), family byte'ının bit7'si = sol el.
        // v11 (2026-09-24) MATRİARK MP PAKETİ — mesaj kümesi büyüdü VE iki payload değişti:
        //   • YENİ 103-108 (NetBossBridge + NetPlayerBridge): H2C_BossPhase / H2C_BossState (15 Hz unreliable) /
        //     H2C_BossFire / C2H_BossHitClaim / H2C_BossDied / H2C_PlayerKnockdown. 102 (ConsumableUse) enum'a belge
        //     olarak yazıldı — ağda değişiklik yok. v10 build bu tipleri tanımaz (boss client'ta hiç görünmezdi).
        //   • PlayerState: bayrak bit4 = knockdown aktif. Byte sayısı aynı, ANLAM değişti (v9 emsali).
        //   • H2C_PlayerDamaged: payload sonuna armorPen Byte (boss zırh delmesi sahibe taşınır).
        //   (v12, 2026-09-24) H2C_BossHazard=109 — boss arka yetenekleri (mayın / zehirli gaz) relay'i.
        // v13 (2026-09-30) MRS. FABULOUS (2. boss) — YENİ 110-117 (NetBoss2Bridge): faz / 15 Hz durum / sunum olayı / mermi /
        //   mermi sonu / isabet talebi / lanet / nova itmesi. Payload değişikliği yok; v12 bu tipleri tanımazdı (boss görünmezdi).
        // v14 (2026-10-02) THE CROSSING GUARD (3. boss) — YENİ 118-123 (NetBoss3Bridge): faz / 15 Hz durum / sunum olayı / levha uçuşu /
        //   isabet talebi / oyuncu hareketi (ışınla · it). Payload değişikliği yok; v13 bu tipleri tanımaz (boss görünmezdi).
        // v15 (2026-10-02) THE DOORMAN (4. boss) — YENİ 124-129 (NetBoss4Bridge); C2H_Boss4HitClaim tür+kaynak taşır; zombi snapshot status bit7 = "yerden kalkıyor";
        //   H2C_ZombieDied bayrağı bit2 = "canlıyken kaldırıldı" (anlam değişiklikleri). v14 bu tipleri tanımaz.
        // v16 (2026-10-05) YETENEK DENETİMİ — YENİ 130-134 (C2H_AbilityEffectClaim / C2H-H2C_AbilityState / C2H_TerrainScanReq /
        //   H2C_TerrainScanResult); 45/46 +point+targetId; 51/52 +flags; 53/54 +zoneSeq+power; 100 +ownerNetId (op 2 FIFO / 3 ömür); 101 +power+area;
        //   PlayerState bit7 fastMove. v15 bu tipleri/payload'ları tanımaz.
        // v17 (2026-10-06) UPGRADE SİSTEMİ — YENİ 135-141 (upgrade durumu, takım işareti, FX relay (iki kanallı), Kır-Aç zırh bastırma); 43 +victimNetId; 21 +kind; 99 +ownerNetId; 51/52 Aşındırıcı çarpanı takım kırılganlığı anlamında; 130 Slow/Root türleri ve "wup:" kaynakları.
        // v18 (2026-10-06) MERMİ SİSTEMİ — YENİ 142-145 (silah alma talebi + host hakemliği; doldurma animasyonu relay'i); 80/81 yükü 5 → 6 bayt (+animRate); + 146-147 laptop/kart temposu (claim talebi + host laptop durumu).
        // v19 (2026-10-06) PAKET 2 — YENİ 148 H2C_ZombieKimlik (zombi hayat profili: stil / tohum / bayrak / şampiyon) + 149 H2C_ZombieBlast
        //   (şampiyon ölüm patlaması görseli) + 150 H2C_ZombieHavuzPlani (client havuz ısıtması); H2C_Snapshot zombi kaydı 16→17 B (davranış
        //   baytı), başlıktaki canlı sayısı heykel hariç; tam sürümde uzak avare heykelleri seyrek akışta; C2H_HitClaim tavanı kurbanın MaxHp'sine
        //   göre (payload aynı). v18 bu tipleri/kaydı tanımaz.
        // v20 (2026-10-06) PAKET 3 — aggro merdiveni + ilgi noktaları: H2C_ZombieCue yeni kind'lar 6 (eskalasyon) / 7 (alarm çığlığı) /
        //   8 (yerinde dönüş); snapshot davranış baytında ilgi noktası pozu (bit2-4) ve şüpheli "?" taşıyıcısı (bit6) kullanılır. Yeni
        //   mesaj id'si YOK. v19 bu kind'ları/bitleri tanımaz.
        // v21 (2026-10-06) PAKET 4 — YENİ 152 H2C_LesciYeme (Leşçi yeme kenarı: hedefledi/yiyor/bıraktı) + 153 H2C_KalintiYendi (kalıntı kalktı,
        //   Leşçi yığını/ölçeği); ölüm kalıntısı 43'ten türetilir (payload aynı); yeme döngüsü snapshot davranış baytının poz bitlerinde. v20 bu tipleri tanımaz.
        // v22 (2026-10-07) PAKET 5 — zombi ekipmanı + tip imzaları: YENİ 156 H2C_ZombieHamle (şarj/atış/koni/kabarma/işaret olayları, 17 B kayıt);
        //   41 bayrak baytı (patlayıcı + DamageKind 4 bit + parça idx + patlama merkezi/yarıçap, 15/16/22 B); 95 + bayrak baytı (idx = ekipman yuvası);
        //   148 10 → 13 B (donanim + kirik + durum); 92 cue 9 LeapIptal / 10 KomboKesildi + TelegraphKind 12-15; 93 kind 7 DestekBagi (+hedef +süre) /
        //   8 KoniPuskurtme / 9 SarjCarpma; 21 DamageKind.Bleed = 8; 59 AttackType 5-9; 149 tür 1 = sırt bidonu; snapshot davranış bit7 = StalkerGizli;
        //   City _datas 34-37 (*Tam ZD'ler). v21 bu tipleri/payload'ları tanımaz.
        // v23 (2026-10-09) KOPMA YUVASI — run ortasında kopan oyuncu artık PlayerLeft (5) ile SİLİNMEZ: YENİ 10 H2C_PlayerDisconnected
        //   (kayıt + upgrade'ler korunur, kabuk dünyadan çekilir). v22 client 10'u tanımaz → kopuğun donuk kabuğu kalırdı.
        // v24 (2026-10-09) YENİDEN BAĞLANMA — YENİ 11-15 (PlayerReconnected / RejoinRequest / JoinInProgress / RejoinWait / RejoinRefused);
        //   H2C_Welcome oyuncu kaydına +1 B kopuk bayrağı (dönen oyuncu diğer kopukları donuk kabuk sanmasın).
        // v25 (2026-10-11 k01) ZOMBİ GÜCÜ — 148 H2C_ZombieKimlik `sampiyon` UShort'unun üst baytı = dalga can kodu (ZombieProfile.gucCanKodu):
        //   kabuk host'un ölçekli MaxHp'sini kurar. v24 okuyucusu üst baytı maskeler → kabuk ×1 canla kurulur (İnfaz claim'i ıskalar) — karışık
        //   build eşleşmesin. (Tam sürüm 16 dalgaya da bu sürümde geçti: dalga seti/boss takvimi farklı build'ler zaten uyumsuz.)
        //   (2026-10-12 denge) can kodu adımı ×0,01 → ×0,02 (ZombieProfile.GucCanAdimi) — v25 yayımlanmadı, sürüm AYNI kaldı.
        // v26 (2026-10-14 gece) BOSS AÇIK PENCERESİ — boss HitClaim'leri (106 / 115 / 122) sonuna DamageKind baytı (127 zaten taşıyordu);
        //   boss olay türleri: Fabulous 112 → 14 YildirimKilit / 15 IyilesmeKesildi / 16 AcikPencere (+ Yildirim değer=1 kilitli konum, AuraKapa a=1
        //   kırıldı); Crossing Guard 120 → 14 AcikAc / 15 AcikKapat; Doorman 126 → 60 AcikPencere / 61 KapiKirildi / 62 AsiriIsinma; Matriark
        //   durum baytı bit5 BayrakAcik / bit6 BayrakAcikFaz. Yeni mesaj id'si YOK. v25 client'ı claim'in son baytını okumaz → host taşma der → red.
        //   Düşman mekanikleri: 148 şampiyon alt baytı bit7 = Kuduz (SampiyonMaskesi 0xFF); 156 ZombieHamleTuru.Ciglik = 6 (Çığırtkan kanalı).
        // v27 (2026-10-14) LOOT YERLEŞİMİ — mesaj formatı AYNI, ama client dünya loot'unu host'un seed'inden KENDİ tablo + marker kopyasıyla
        //   yeniden üretir: WorldLootTable (yarı ateşli yarı melee, grup içi eşit; minSpacing 4→3) ve City "item konumlari" (252→302, 39'u
        //   taşındı) değişti → v26 client farklı eşya/konum görürdü (alınan eşya id'leri kayardı). Ayrıca Bloater gaz birleştirmesi host↔client kuralı.
        // v28 (2026-10-15 gece) DALGA TEMPOSU — H2C_WaveProgress (61) sonuna bayrak Byte (bit0 = son saldırı / dalga finali) + YENİ 75 H2C_DalgaCephesi
        //   (yönlü akın uyarısı: dalga · puls · açı UShort · merkez PositionHalf · uyarı sn×10 · tip index; NetGameBridge). v27 client 61'in son baytını
        //   okumaz, 75'i tanımaz (uyarı/kart görünmezdi) — karışık build eşleşmesin. (Full16 dalga verisi de puls/cephe alanlarıyla değişti.)
        // v29 (2026-10-15 MP buff görünürlüğü) YENİ 76 C2H_WupEfekt / 77 H2C_WupEfekt — silah upgrade etkisi genel kanalı (tür 1 FIRLATMA: Kesik
        //   Dalgası / Balta-Mızrak Fırlatma / Bumerang uçan görseli artık herkeste; tür 2 KANAMA: client'ın imza kanaması host + diğer client'larda).
        //   v28 client 76/77'yi tanımaz → takım arkadaşının dalgası/fırlatması yine görünmezdi — karışık build eşleşmesin.
        // v30 (2026-10-16 bitiş sinematiği) YENİ 78 H2C_BitisSinematigi — zafer öncesi kaçış sahnesi (tohum Int). v29 client 78'i tanımaz →
        //   sinematik yerine host'un sinematiği boyunca ~45 sn oyun ekranında bekler, sonra panel — karışık build eşleşmesin.
        // v31 (2026-10-17 ölüm çeşitliliği) H2C_ZombieDied kaydına 2. bayt (ölüm ayrıntısı: şiddet/kafa, ileride uzuv kopması) + yön bitleri her
        //   ölümde. v30 okuyucu kayıt başına 1 bayt bekler → batch'in kalanını kaydırırdı — karışık build eşleşmesin.
        // v32 (2026-10-18 yeni silahlar + atılabilirler) NetWeaponCatalog'a 13 silah (ad sıralı → mevcut WeaponKey baytları kayar) + YENİ
        //   170-177 atılabilir mesajları (AtilabilirSistemi.Ag). v31 client katalog index'lerini yanlış silaha eşler, 170-177'yi tanımazdı.
        // v33 (2026-10-18 tekrar oynama paketi) YENİ 178-179 silah kilidi (host'un loot maskesi — client dünya loot'unu onunla üretir; v32 client
        //   maskesiz üretip farklı eşya görürdü), 180-183 laptop çatalı + kart yeniden çekme (taban claim'leri 146 yerine 181), 184 sonsuz kuşatma,
        //   185-187 lanetler + dost ateşi, 190-191 kozmetik.
        // v34 (2026-10-18 yetenek hissi) 192/193/195/197 + 45/46 sonuna uçuş/iniş baytları.
        // v35 (2026-10-19 çift el) C2H/H2C_MeleeSwing (80/81) bayrak baytı bit2 = ÇİFTE VURUŞ (iki eldeki melee birlikte — kabuk TN=6);
        //   bit2'siz iki elli savurma kabukta artık o elin TEK savurması (TN=4 + Side). Karma çift (tabanca + melee) kabuğu el baytlarından
        //   çözer (ek alan yok). v34 client bit2'yi tanımaz → her iki-elli savurmayı çift oynatırdı, karma çiftte tabanca atışını tam gövde
        //   pistol klibiyle — karışık build eşleşmesin. Yeni mesaj id'si HARCANMADI (boş: 188, 189, 194, 196, 198+).
        // v36 (2026-10-19 silahlar özelliklerine göre) 80/81 bayrak baytı bit3 = TESTERE temas tick'i (kabuk savurma yerine itme pozunu tutar),
        //   bit4 = SÜNGÜ saplaması (ateşli silahta melee=true; kabuk saplama pozunu oynar). v35 client bu bitleri tanımaz → testereyi her
        //   0,4 sn'de bir balta savurması, süngüyü tüfekle "melee savurma" olarak oynatırdı. Yeni mesaj id'si HARCANMADI.
        public const ushort ProtocolVersion = 36;

        public enum SessionRole : byte { Offline = 0, Host = 1, Client = 2 }

        public struct NetPlayerInfo
        {
            public byte netId;
            public ulong steamId;
            public bool isLocal;
            /// <summary>Karakter gövde seçimi (SelectedCharacter.Bodies formatı, ';' ayrık — N-1 senkronu).
            /// Boş = seçim yok (kabuk, klonlandığı lokal görünümde kalır).</summary>
            public string bodies;
            /// <summary>Operatör kimliği (OperatorDefinition.operatorId) — şimdilik bilgi amaçlı taşınır.</summary>
            public string operatorId;
            /// <summary>(2026-10-09) RUN ORTASINDA bağlantısı koptu: kayıt ve netId'si koşu sonuna dek KORUNUR (yuva ayrılmış),
            /// ama yayınlara dahil edilmez, ölçek hesabına sayılmaz, kabuğu dünyadan çekilir. Bkz. <see cref="PlayerDisconnected"/>.</summary>
            public bool kopuk;
        }

        public static NetworkSession Instance { get; private set; }

        public SessionRole Role { get; private set; } = SessionRole.Offline;
        public bool IsHost => Role == SessionRole.Host;
        public bool IsActive => Role != SessionRole.Offline;
        public byte LocalNetId { get; private set; }
        public ulong HostSteamId { get; private set; }

        /// <summary>Oturumdaki oyuncular (lokal dahil). Köprüler OnEnable'da bunu replay eder.</summary>
        public IReadOnlyList<NetPlayerInfo> Players => _players;

        /// <summary>Oyun tarafı mesaj kayıtları buradan (PlayerState, HitClaim... — Sandbox köprüleri).</summary>
        public NetMessageDispatcher Dispatcher { get; private set; }

        public event Action<NetPlayerInfo> PlayerJoined;
        public event Action<NetPlayerInfo> PlayerLeft;
        /// <summary>(2026-10-09) RUN ORTASINDA bir oyuncunun bağlantısı koptu (lobiden çıkış, sessizlik ya da P2P hatası). PlayerLeft'ten
        /// FARKI: kayıt <see cref="Players"/>'ta <c>kopuk = true</c> olarak KALIR (yuva ayrılmış). Dinleyiciler kabuğu dünyadan çeker,
        /// HUD'da "bağlantı koptu" gösterir; upgrade kayıtları SİLİNMEZ.</summary>
        public event Action<NetPlayerInfo> PlayerDisconnected;
        /// <summary>(2026-10-09) Kopuk oyuncu aynı koşuya geri döndü (aynı netId). Dinleyiciler kabuğu dünyaya geri açar.</summary>
        public event Action<NetPlayerInfo> PlayerReconnected;
        /// <summary>(2026-10-09) HOST: dönen oyuncuya DÜNYA DURUMU gönderme anı (steamId, netId). Köprüler kendi durumlarını
        /// <see cref="SendEventTo"/> ile yollar — SENKRON çağrılır, H2C_BeginRun'dan ÖNCE (reliable kanal sıralı: dönen oyuncu durumu
        /// koşuya girmeden alır). Yan etki üretmeyen "durum" mesajları kullanılmalı (olay tekrarı banner/ses seli yapar).</summary>
        public event Action<ulong, byte> PeerRejoined;
        /// <summary>(2026-10-09) Oturum KAPANMAK ÜZERE (EndLocal başı; rol/netId/RunAktif henüz silinmedi, oyun sahnesi hâlâ yüklü).
        /// Karakter paketi son durumu burada diske yazar — kopmada sahne bir sonraki adımda boşaltılır.</summary>
        public event Action OturumKapaniyor;
        /// <summary>(2026-10-09) HOST: Gameplay katmanı (NetGameBridge) dalga arası penceresini bildirir. Dönen oyuncu YALNIZ bu
        /// pencerede içeri alınır (karar: dalga/boss ortasında durum aktarımı yok).</summary>
        public bool DonusPenceresiAcik { get; set; }
        /// <summary>(2026-10-09) CLIENT: bu oturum bir yeniden bağlanma — köprüler (karakter paketi restore vb.) okur.</summary>
        public bool YenidenBaglanma { get; private set; }
        /// <summary>(2026-10-09) Etkin koşunun kimliği (host üretir, lobi verisi "run"); 0 = yok.</summary>
        public ulong RunId => _runId;
        /// <summary>(2026-10-09 aşama 4) Bu oturum HOST GÖÇÜYLE sürdürülen bir koşu — host kontrol noktasından başlatır, herkes karakter
        /// paketini geri yükler (Gameplay okur).</summary>
        public bool DevamOturumu { get; private set; }
        /// <summary>(2026-10-09 aşama 3) Host'tan gelen son koşu kontrol noktası. Oturum kapanınca SİLİNMEZ (göç kopmadan SONRA başlar);
        /// koşu bitince / yeni koşu başlarken silinir.</summary>
        public KosuKontrolNoktasi SonKontrolNoktasi { get; private set; }
        public void KontrolNoktasiSakla(KosuKontrolNoktasi k) { if (k != null && k.runId != 0) SonKontrolNoktasi = k; }

        /// <summary>(2026-10-09) BeginRun ile açılır, oturum bitince kapanır. Kopma politikası buna bakar: run öncesi (bariyer) ayrılan
        /// oyuncu eskisi gibi SİLİNİR, run ortası kopan oyuncunun yuvası korunur.</summary>
        public bool RunAktif { get; private set; }

        /// <summary>(2026-10-09) Bağlı (kopuk olmayan) oyuncu sayısı — lokal dahil. Dalga/boss ölçeği ve "takım" hesapları BUNU kullanmalı
        /// (<see cref="Players"/>.Count kopukları da sayar).</summary>
        public int BagliOyuncuSayisi
        {
            get { int n = 0; for (int i = 0; i < _players.Count; i++) if (!_players[i].kopuk) n++; return n; }
        }

        /// <summary>(2026-10-09) Bu netId bağlı bir oyuncu mu (kayıt var ve kopuk değil).</summary>
        public bool BagliMi(byte netId)
        {
            for (int i = 0; i < _players.Count; i++) if (_players[i].netId == netId) return !_players[i].kopuk;
            return false;
        }
        public event Action SessionStarted; // lokal oyuncu dahil ilk kurulum tamam (spawn/bridge) — RUN henüz başlamaz
        public event Action SessionEnded;
        /// <summary>MP barrier açıldı: HERKESİN sahnesi yüklendi → RUN başlar. Host WaveDirector'u burada tetikler.</summary>
        public event Action AllPlayersReady;

        readonly List<NetPlayerInfo> _players = new();
        GameNetTransport _transport;
        SteamLobbyService _lobby;
        readonly NetWriter _writer = new NetWriter();
        byte _nextNetId = 1;

        // ---- MP sahne-hazır barrier ----
        readonly System.Collections.Generic.HashSet<ulong> _expectedMembers = new(); // host: START anındaki client'lar (self hariç)
        readonly System.Collections.Generic.HashSet<ulong> _readyMembers = new();     // host: Hello gönderen (sahnesi yüklenen) client'lar
        // (2026-10-13 Steam yorumu: "%98'e kadar yükledi, yeniden yükledi, odaya attı") 30 sn City yüklemesi için kısaydı — yavaş diskli/az
        // RAM'li makinede istemci yetişemeyince host START'ı iptal ediyordu. Kopan oyuncu lobiden çıkınca zaten düşer; uzun tavan zararsız.
        const float BarrierTimeout = 120f;       // host: bu sürede herkes yüklemezse START iptal
        const float ClientBarrierTimeout = 150f; // client: bu sürede BeginRun/Abort gelmezse lobiye dön (host kopmuş olabilir) — host tavanından uzun
        /// <summary>Menüye/lobiye dönünce gösterilecek (temalı) iptal mesajı. MainMenuController Start'ta okur+temizler.</summary>
        public static string PendingAbortMessage;

        /// <summary>BUG 5 — bu makinede RUN BİTTİ Mİ (RunEndEvent yayınlandı; RunEndController set eder — asmdef yönü
        /// Gameplay→Online olduğundan bayrak BURADA yaşar, oyun katmanı yazar). Host'un EndSession'ı geldiğinde run
        /// bittiyse oturum "gerçekten geçersiz" DEĞİLDİR: client menüye ATILMAZ, RunEnd panelinde kalır ve kendi
        /// tuşuyla çıkar. Sıfırlama: her oturum başlangıcı (Host/ClientRoutine) + domain-reload-kapalı editör için
        /// SubsystemRegistration (statik sızıntı dersi — GameUiState/EnsureLayers vakalarıyla aynı aile).</summary>
        public static bool RunEndedLocal;

        // Domain reload KAPALI editörde statikler play oturumları arasında SIZAR (proje dersi) — temiz başla.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            RunEndedLocal = false;
            PendingAbortMessage = null;
            s_jeton = null; s_jetonOkundu = false;   // (2026-10-16) dönüş jetonu önbelleği
        }

        /// <summary>SteamBootstrap.Awake çağırır (servisler kurulduktan sonra).</summary>
        public void Initialize(SteamLobbyService lobby, SteamP2PTransport p2p = null)
        {
            Instance = this;
            _lobby = lobby;
            // (2026-10-09) P2P oturum hatası (Steam'in tek global callback'i; davet servisiyle PAYLAŞILIR). Facepunch belgesi: hata anında
            // kuyruktaki gönderilmemiş paketler DÜŞER → reliable olay akışı artık güvenilmez, kopma sayılır.
            _p2p = p2p;
            if (_p2p != null) _p2p.ConnectionFailed += OnP2PConnectionFailed;
            Dispatcher = new NetMessageDispatcher();
            _transport = new GameNetTransport(Dispatcher);
            _transport.PacketFrom = OnPacketFrom;   // host canlılık damgası (bkz. HostSessizlikTavani)
            _hostSonPaket = 0f; _hostKaybiBildirildi = false; _hostNobetiSilahli = false;
            _bitisNedeni = null;

            Dispatcher.Register(NetMessageType.H2C_StartGame, OnStartGameMsg);
            Dispatcher.Register(NetMessageType.C2H_Hello, OnHelloMsg);
            Dispatcher.Register(NetMessageType.H2C_Welcome, OnWelcomeMsg);
            Dispatcher.Register(NetMessageType.H2C_PlayerJoined, OnPlayerJoinedMsg);
            Dispatcher.Register(NetMessageType.H2C_PlayerLeft, OnPlayerLeftMsg);
            Dispatcher.Register(NetMessageType.H2C_EndSession, OnEndSessionMsg);
            Dispatcher.Register(NetMessageType.H2C_BeginRun, OnBeginRunMsg);
            Dispatcher.Register(NetMessageType.H2C_AbortStart, OnAbortStartMsg);
            Dispatcher.Register(NetMessageType.C2H_VersionReject, OnVersionRejectMsg);
            Dispatcher.Register(NetMessageType.H2C_PlayerDisconnected, OnPlayerDisconnectedMsg);
            Dispatcher.Register(NetMessageType.H2C_PlayerReconnected, OnPlayerReconnectedMsg);
            Dispatcher.Register(NetMessageType.C2H_RejoinRequest, OnRejoinRequestMsg);
            Dispatcher.Register(NetMessageType.H2C_JoinInProgress, OnJoinInProgressMsg);
            Dispatcher.Register(NetMessageType.H2C_RejoinWait, OnRejoinWaitMsg);
            Dispatcher.Register(NetMessageType.H2C_RejoinRefused, OnRejoinRefusedMsg);
            Dispatcher.Register(NetMessageType.H2C_KontrolNoktasi, OnKontrolNoktasiMsg);

            _lobby.StartRequested += OnLobbyStartRequested;
            _lobby.MemberLeft += OnLobbyMemberLeft;
            _lobby.LobbyLeft += OnLocalLeftLobby;
            _lobby.LobbyEntered += OnLobbyEnteredDonus;   // (2026-10-09) kadrodaysam ve koşu sürüyorsa geri dön
            SteamBootstrap.ReadyChanged += OnSteamHazirDonus;   // (2026-10-16) Steam geri gelince de dene (aşağıda)
            StartCoroutine(SogukAcilisDonusu());            // (2026-10-09) oyun yeniden açıldı: disk jetonu varsa o lobiye katıl
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (_lobby != null)
            {
                _lobby.StartRequested -= OnLobbyStartRequested;
                _lobby.MemberLeft -= OnLobbyMemberLeft;
                _lobby.LobbyLeft -= OnLocalLeftLobby;
                _lobby.LobbyEntered -= OnLobbyEnteredDonus;
            }
            SteamBootstrap.ReadyChanged -= OnSteamHazirDonus;
            if (_p2p != null) _p2p.ConnectionFailed -= OnP2PConnectionFailed;
        }

        SteamP2PTransport _p2p;

        // ── İSTEMCİ KOPMA NÖBETİ (2026-10-09, HOST) ────────────────────────────────────────────────
        // BUGÜNE KADAR: host bir client'ın koptuğunu YALNIZ Steam lobi çıkışından öğreniyordu. P2P kopup Steam'i açık kalan client
        // (çoğu gerçek kopma) lobide kalır → host hiçbir şey öğrenmez: kabuk donuk durur, zombiler ve boss ona saldırır, host boşluğa
        // hasar yollar, "takımda ayakta kimse yok" kontrolü donuk kabuğu "ayakta" sayıp run sonunu engelleyebilirdi. Client 15 Hz
        // PlayerState gönderdiği için birkaç saniyelik sessizlik kesin sinyaldir (host nöbetinin aynası).
        [Tooltip("HOST: run sırasında bir client'tan bu kadar saniye hiç paket gelmezse bağlantısı koptu sayılır (yuvası korunur).")]
        [SerializeField] float _istemciSessizlikTavani = 8f;
        readonly Dictionary<ulong, float> _istemciSonPaket = new();
        float _istemciNobetSonraki;

        // ── HOST'UN KENDİ KOPMASI (2026-10-16) ────────────────────────────────────────────────────────
        // BUGÜNE KADAR: host'un interneti gidince (Steam açık, çevrimdışı) host bunu HİÇ anlamıyordu — takımı 8 sn'de "koptu" sayıp
        // dalgayı TEK BAŞINA sürdürüyordu; bu sırada Steam onu lobiden düşürünce takım koşuyu göçle kendine alıyordu → iki ayrı oyun,
        // eski host asla geri dönemiyordu. Artık: takımın TAMAMI sessiz + Steam çevrimdışı (bir süre) = kopan BİZİZ → hostluğu bırak
        // (lobiden çık; koşu verisi lobide kalır, göçü yeni sahip yapar), jeton KALIR → bağlantı gelince oyuncu olarak geri katıl.
        [Tooltip("HOST: takımın tamamı kopmuşken Steam bu kadar saniye çevrimdışı kalırsa kopan host'un kendisi sayılır (hostluk devredilir).")]
        [SerializeField] float _hostCevrimdisiTavani = 10f;
        float _hostCevrimdisiSure;
        bool _hostKendiKoptu;

        // ── (2026-10-18) YÜKLEME EKRANI DURUM MESAJLARI ──────────────────────────────────────────────────────────
        // Host kopunca kalanlar menüye düşüp yeni host'a yeniden bağlanıyor; dönen oyuncu dalga sonunu bekliyor. Bu sürede yükleme ekranında
        // rastgele ipucu yerine NE OLDUĞU yazar (SceneLoader.DurumMesaji). Koşu başlayınca (BeginRun) ya da girişim boşa çıkınca temizlenir.
        /// <summary>Gameplay katmanı bağlar (NetGameBridge): host'un şu anki dalga numarası — dönüş bekleme nabzında gider. Yoksa 0.</summary>
        public static System.Func<byte> MevcutDalgaKancasi;
        static void Durum(string etiketAnahtar, string metin) { if (SceneLoader.Instance != null) SceneLoader.Instance.DurumMesaji(Outposters.Localization.Loc.Get(etiketAnahtar), metin); }
        static void DurumTemizle() { if (SceneLoader.Instance != null) SceneLoader.Instance.DurumTemizle(); }
        static void DurumHostKoptu() => Durum("loading.status.host_lost.label", Outposters.Localization.Loc.Get("loading.status.host_lost"));
        static void DurumBenKoptum() => Durum("loading.status.self_lost.label", Outposters.Localization.Loc.Get("loading.status.self_lost"));
        string UyeAdi(ulong steamId)
        {
            if (_lobby != null) foreach (var m in _lobby.GetMembers()) if (m.SteamId == steamId && !string.IsNullOrEmpty(m.Name)) return m.Name;
            return "?";
        }

        void HostKendiBaglantisiniDenetle()
        {
            if (!IsHost || !RunAktif || RunEndedLocal || _hostKendiKoptu || _players.Count < 2 ||
                BagliOyuncuSayisi > 1 || SteamLobbyService.IsSteamOnline || _lobby == null)
            { _hostCevrimdisiSure = 0f; return; }
            _hostCevrimdisiSure += Time.unscaledDeltaTime;
            if (_hostCevrimdisiSure < _hostCevrimdisiTavani) return;
            _hostKendiKoptu = true;
            Debug.LogWarning($"[NetSession] HOST ÇEVRİMDIŞI ({_hostCevrimdisiTavani:0} sn, takım sessiz) — hostluk bırakılıyor, bağlantı gelince geri katılınacak.");
            BitisNedeni("host cevrimdisi (internet koptu)");
            _gocIcinCikis = true;   // EndLocal lobi koşu verisini SİLMESİN (yeni sahip okur)
            _lobby.Leave();         // → OnLocalLeftLobby → AbortRoutine → menü (bilinçli çıkış DEĞİL: jeton kalır) → SogukAcilisDonusu çevrimiçini bekler
            PendingAbortMessage = Outposters.Localization.Loc.Get("mp.self_lost");   // OnLocalLeftLobby'nin "host koptu" metnini ez
            DurumBenKoptum();
        }

        void IstemciSessizliginiDenetle()
        {
            if (!IsHost || !RunAktif || RunEndedLocal) return;   // run bittiyse yer tutmanın anlamı yok
            float simdi = Time.unscaledTime;
            if (simdi < _istemciNobetSonraki) return;
            _istemciNobetSonraki = simdi + 0.5f;
            for (int i = _players.Count - 1; i >= 0; i--)
            {
                var p = _players[i];
                if (p.isLocal || p.kopuk) continue;
                if (!_istemciSonPaket.TryGetValue(p.steamId, out float son)) { _istemciSonPaket[p.steamId] = simdi; continue; }
                if (simdi - son >= _istemciSessizlikTavani) IstemciKoptu(p.steamId, $"sessiz ({_istemciSessizlikTavani:0} sn paket yok)");
            }
        }

        /// <summary>HOST: run ortasında bir client'ın bağlantısı koptu — kaydı SİLME, kopuk işaretle, bağlı herkese duyur. İdempotent.</summary>
        void IstemciKoptu(ulong steamId, string neden)
        {
            int idx = FindBySteamId(steamId);
            if (idx < 0 || _players[idx].isLocal || _players[idx].kopuk) return;
            var p = _players[idx];
            p.kopuk = true;
            _players[idx] = p;
            _istemciSonPaket.Remove(steamId);
            // eski oturumu kapat: kuyruktaki bayat reliable paketler dönüşte teslim edilmesin (yeniden bağlanma temiz başlasın)
            try { Steamworks.SteamNetworking.CloseP2PSessionWithUser(steamId); } catch { /* Steam kapalı — zararsız */ }
            var w = BeginWrite();
            w.Byte(p.netId);
            BroadcastEvent(NetMessageType.H2C_PlayerDisconnected, w);   // kopuklar zaten atlanır
            PlayerDisconnected?.Invoke(p);
            OLog.Iz($"[NetSession] oyuncu koptu: netId={p.netId} neden={neden} (bagli {BagliOyuncuSayisi}/{_players.Count})");
        }

        // CLIENT: host "X koptu" dedi
        void OnPlayerDisconnectedMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            byte id = r.Byte();
            for (int i = 0; i < _players.Count; i++)
            {
                if (_players[i].netId != id || _players[i].kopuk) continue;
                var p = _players[i];
                p.kopuk = true;
                _players[i] = p;
                PlayerDisconnected?.Invoke(p);
                OLog.Iz($"[NetSession] takim arkadasi koptu: netId={id}");
                return;
            }
        }

        // Steam P2P oturum hatası (her iki rol). Davet servisi de aynı olayı dinler; o yalnız bekleyen davetlere bakar.
        void OnP2PConnectionFailed(ulong steamId, Steamworks.P2PSessionError hata)
        {
            if (!IsActive || !RunAktif || RunEndedLocal) return;
            if (IsHost) { IstemciKoptu(steamId, "p2p hata " + hata); return; }
            if (Role == SessionRole.Client && steamId == HostSteamId && !_hostKaybiBildirildi)
            {
                _hostKaybiBildirildi = true;
                Debug.LogWarning($"[NetSession] HOST P2P HATASI ({hata}) — lobiye dönülüyor.");
                BitisNedeni("host p2p hata " + hata);
                PendingAbortMessage = Outposters.Localization.Loc.Get("mp.abort_lost");
                DurumHostKoptu();
                StartCoroutine(AbortRoutine());
            }
        }

        // ── HOST KAYBI NÖBETİ (2026-09-07) ────────────────────────────────────────────────────────
        // BUGÜNE KADAR: client host'un çöktüğünü HİÇ fark etmiyordu. OnLobbyMemberLeft'in ilk satırı
        // `if (!IsHost) return;` ve gameplay transport'u Steam'in ConnectionFailed'ine abone değil
        // (o yalnız DAVET kanalına bağlı). Host çökünce client donmuş, boş bir şehirde asılı kalıyordu:
        // WaveDirector + BrainController client'ta kapalı, zombi kabukları timeout'la despawn oluyor,
        // tek çıkış ESC. Host 10-15 Hz snapshot gönderdiği için birkaç saniyelik sessizlik KESİN sinyaldir.
        [Tooltip("CLIENT: host'tan bu kadar saniye hiç paket gelmezse bağlantı koptu sayılır. Host 10-15 Hz " +
                 "snapshot gönderir; 6 sn hem kesin hem de kısa hıçkırıkları yanlışlıkla kopma saymaz.")]
        [SerializeField] float _hostSessizlikTavani = 6f;

        float _hostSonPaket;      // unscaledTime; 0 = henüz ölçüm yok
        bool _hostKaybiBildirildi;
        // (2026-09-08) NÖBET YALNIZ RUN BAŞLAYINCA SİLAHLANIR. REGRESYON DERSİ: nöbet Role=Client
        // olduğu an başlıyordu, oysa ClientJoinRoutine Role'ü sahne YÜKLENMEDEN ÖNCE Client yapıyor.
        // Şehir sahnesi 6 sn'den uzun yükleniyor ve host o sırada kendi bariyerinde Hello beklediği
        // için HİÇ paket göndermiyor → 6. saniyede "host koptu" sanılıp AbortRoutine'e giriliyordu.
        // Belirti birebir: client'ta yükleme ekranı iki kez dolup (oyun sahnesi + menü) ana menüye
        // düşme, host'un tek başına oyuna girmesi. Bariyer BeginRun ile açılana kadar sessizlik NORMAL.
        bool _hostNobetiSilahli;

        // (2026-10-07 log hijyeni) "[NetSession] oturum bitti" [Iz] satırının KOPMA NEDENİ — çökme/kopma raporunda "host mu düştü, biz mi
        // çıktık" tek satırda okunsun. İlk yazan kazanır (AbortRoutine'in EndLocal'ine kadar başka yol ezmesin); EndLocal tüketir.
        string _bitisNedeni;
        void BitisNedeni(string neden) { if (_bitisNedeni == null) _bitisNedeni = neden; }

        void OnPacketFrom(ulong sender)
        {
            if (Role == SessionRole.Client && sender == HostSteamId) _hostSonPaket = Time.unscaledTime;
            else if (Role == SessionRole.Host) _istemciSonPaket[sender] = Time.unscaledTime;   // (2026-10-09) istemci kopma nöbeti
        }

        void Update()
        {
            _transport?.Poll(); // oturum yokken de dinle (H2C_StartGame oturumdan ÖNCE gelir)
            HostSessizligiDenetle();
            IstemciSessizliginiDenetle();
            DonusleriIsle();
            DonusJetonunuTazele();
            HostKendiBaglantisiniDenetle();
        }

        void HostSessizligiDenetle()
        {
            if (_hostKaybiBildirildi || Role != SessionRole.Client || !IsActive) return;
            if (!_hostNobetiSilahli) return; // bariyer açılmadan (BeginRun) sessizlik normal — bkz. alan notu
            if (_hostSonPaket <= 0f) { _hostSonPaket = Time.unscaledTime; return; } // ilk kare: saati kur
            if (Time.unscaledTime - _hostSonPaket < _hostSessizlikTavani) return;

            _hostKaybiBildirildi = true;
            Debug.LogWarning($"[NetSession] HOST SESSİZ ({_hostSessizlikTavani:0} sn) — bağlantı koptu sayılıyor, lobiye dönülüyor.");
            BitisNedeni("host sessiz (paket gelmiyor)");
            PendingAbortMessage = Outposters.Localization.Loc.Get("mp.abort_lost");
            DurumHostKoptu();
            StartCoroutine(AbortRoutine());
        }

        // ------------------------------------------------------------------ gönderim yardımcıları

        /// <summary>Host'a reliable event (client tarafı).</summary>
        public void SendEventToHost(NetMessageType type, NetWriter payload)
        {
            if (Role == SessionRole.Client) _transport.SendEvent(HostSteamId, type, payload);
        }

        /// <summary>Host'a unreliable durum (client tarafı).</summary>
        public void SendStateToHost(NetMessageType type, NetWriter payload)
        {
            if (Role == SessionRole.Client) _transport.SendState(HostSteamId, type, payload);
        }

        /// <summary>TÜM remote oyunculara (host tarafı yayın).</summary>
        // (2026-10-09) kopuk oyunculara yayın YOK — kapalı oturuma paket kuyruklamak boşa (ve dönüşte bayat teslimat riski)
        public void BroadcastEvent(NetMessageType type, NetWriter payload, ulong exceptSteamId = 0)
        {
            for (int i = 0; i < _players.Count; i++)
                if (!_players[i].isLocal && !_players[i].kopuk && _players[i].steamId != exceptSteamId)
                    _transport.SendEvent(_players[i].steamId, type, payload);
        }

        public void BroadcastState(NetMessageType type, NetWriter payload, ulong exceptSteamId = 0)
        {
            for (int i = 0; i < _players.Count; i++)
                if (!_players[i].isLocal && !_players[i].kopuk && _players[i].steamId != exceptSteamId)
                    _transport.SendState(_players[i].steamId, type, payload);
        }

        /// <summary>TEK remote oyuncuya reliable event (host tarafı) — BroadcastEvent'in per-player yoluyla AYNI
        /// transport çağrısı; farkı: <c>_players</c> listesine BAKMAZ. NEDEN (2026-08-29 loot seed yarışı): client
        /// bazı istekleri (C2H_ItemSeedReq) sahne AKTİVASYONUNDA, C2H_Hello'dan saniyeler ÖNCE yollar; o anda
        /// listede olmadığından BroadcastEvent cevabı kimseye göndermiyordu. Kendine gönderim yok (host self-loop).</summary>
        public void SendEventTo(ulong steamId, NetMessageType type, NetWriter payload)
        {
            if (!IsHost || steamId == 0 || steamId == HostSteamId) return;
            _transport.SendEvent(steamId, type, payload);
        }

        /// <summary>Paylaşılan writer'ı sıfırlayıp verir (main-thread; Send'den önce doldur).</summary>
        public NetWriter BeginWrite() { _writer.Reset(); return _writer; }

        // ------------------------------------------------------------------ HOST akışı

        void OnLobbyStartRequested()
        {
            if (!_lobby.IsLocalOwner || IsActive) return;
            StartCoroutine(HostStartRoutine());
        }

        IEnumerator HostStartRoutine(bool devam = false, ulong devamRunId = 0)
        {
            Role = SessionRole.Host;
            HostSteamId = SteamBootstrap.LocalId;
            LocalNetId = _nextNetId++;
            RunEndedLocal = false; // yeni run — önceki run'ın "bitti" bayrağı taşınmasın
            // (2026-10-09 aşama 4) göç: aynı koşu kimliği sürer; normal başlangıçta eski koşunun kontrol noktası atılır
            DevamOturumu = devam;
            _devamBaslatiliyor = devam;
            if (devam) _runId = devamRunId; else SonKontrolNoktasi = null;
            // (2026-10-11 Zorluk) koşu kademesi SAHNE YÜKLENMEDEN (avare/ısıtma zombileri doğru canla doğsun): göçte kontrol noktasından, yoksa
            // host'un lobi tercihi (açtığı kademeyle sınırlı, k29). Herkese BeginRun yükünde gider — lobi verisi "zk" yalnız gösterim.
            ZorlukPaylasim.AktifAyarla(devam ? (SonKontrolNoktasi != null ? SonKontrolNoktasi.zorluk : 0) : ZorlukPaylasim.SinirliTercih(lobi: true),
                                       devam ? "host göçü" : "host");

            // Beklenen client seti = START anındaki lobi üyeleri (self hariç). Barrier bunları bekler.
            _expectedMembers.Clear();
            _readyMembers.Clear();
            foreach (ulong member in _lobby.MemberIds)
                if (member != SteamBootstrap.LocalId && (!devam || KadrodaMi(member))) _expectedMembers.Add(member);   // göç: yalnız kadro
            _bitisNedeni = null;
            // (2026-10-28 rdy düzeltmesi) koşu başında kendi "rdy"imi düşür — lobi üye verisi lobi ömrü boyunca kalıcı; sahibin rdy'si START
            // hesabına girmez ama göçte (yeni sahip) ve sonraki lobi ekranında bayat HAZIR görünmesin. Değişmiyorsa yazmaz (hız sınırı).
            _lobby.HaziriDusur();
            OLog.Iz($"[NetSession] HOST basliyor: beklenen client={_expectedMembers.Count}"); // K1 kilometre taşı (tek satır, t=)

            // KENDİMİZİ HEMEN ekle (2026-08-07 fix): eskiden sahne yüklemesi bittikten SONRA eklenirdi.
            // Hızlı yüklenen client'ın C2H_Hello'su o penceredeyken OnHelloMsg Welcome'ı HOST'SUZ kuruyordu
            // ve host için ayrıca H2C_PlayerJoined yayınlanmadığından client host'u kalıcı olarak
            // öğrenemiyordu → host kabuğu client'ta hiç spawn olmaz / spawn olsa da hareketsiz kalırdı.
            // PlayerJoined event'inin erken tetiklenmesi güvenli: köprüler oyun sahnesindedir (henüz yüklü
            // değil, dinleyici yok) ve NetPlayerBridge.OnEnable zaten Players listesini replay eder.
            // KURAL: PlayerJoined'a OYUN SAHNESİ DIŞINDAN (menü/DDOL) abone OLMA — host'un kendi join'i
            // artık menüdeyken yayınlanır; menü katmanı oyuncu listesi isterse Players'ı poll etsin.
            AddPlayer(new NetPlayerInfo
            {
                netId = LocalNetId, steamId = SteamBootstrap.LocalId, isLocal = true,
                bodies = SelectedCharacter.Bodies, operatorId = SelectedCharacter.OperatorId,
            });

            // herkese "sahneyi yükle" (kendimiz hariç) — başta protokol sürümü (N-3 handshake)
            foreach (ulong member in _expectedMembers) StartGameYolla(member);

            // kendi sahnemizi BARRIER-HOLD ile yükle (hazır olunca kapanmaz, herkesi bekler)
            SceneLoader.Instance.LoadGame(GameSceneKey, solo: false, holdAtBarrier: true);
            while (!SceneLoader.Instance.IsAtBarrier && SceneLoader.Instance.IsLoading) yield return null;

            SessionStarted?.Invoke(); // oturum kuruldu (spawn/bridge) — RUN henüz başlamadı

            // BARRIER: tüm client'ların Hello'sunu (sahne yüklendi) bekle. Timeout → START iptal.
            // (2026-08-27) SÜRÜM REDDİ erken çıkışı: uyuşmayan client artık C2H_VersionReject yollar —
            // 30 sn boş bekleyip yanıltıcı "enfekte oldu" mesajı göstermek yerine ANINDA nedenli iptal.
            _versionRejectFrom = 0; _versionRejectVer = 0;
            float t0 = Time.unscaledTime;
            float barrierTavani = devam ? GocBeklemeSuresi : BarrierTimeout;
            float yenidenYolla = Time.unscaledTime + 3f;
            while (IsHost && !AllExpectedReady() && _versionRejectFrom == 0 && Time.unscaledTime - t0 < barrierTavani
                   && (devam || !BeklenenAyrildi()))   // (2026-10-13) tavan 120 sn — lobiden çıkan beklenmez, hemen iptal
            {
                // göç: oyuncular o sırada menü yüklüyor olabilir (StartGame'i yükleme ortasında yok sayarlar) → 3 sn'de bir yeniden
                if (devam && Time.unscaledTime >= yenidenYolla)
                {
                    yenidenYolla = Time.unscaledTime + 3f;
                    foreach (ulong m in _expectedMembers) if (!_readyMembers.Contains(m) && _lobby.IsMember(m)) StartGameYolla(m);
                }
                yield return null;
            }

            if (!IsHost) { _devamBaslatiliyor = false; yield break; } // arada oturum düştü

            // göç: gelemeyen oyuncu koşuyu BEKLETMEZ (60 sn) — sonradan dönüş yolundan girer
            if ((AllExpectedReady() || devam) && _versionRejectFrom == 0)
            {
                _devamBaslatiliyor = false;
                if (devam && !AllExpectedReady())
                    OLog.Iz($"[NetSession] GOC: {GocBeklemeSuresi:0} sn doldu — gelmeyen oyuncular beklenmeden kosu suruyor (sonra donus yolundan girerler)");
                OLog.Iz("[NetSession] herkes hazir: BeginRun yayinlandi, run basliyor");
                RunAktif = true; _istemciSonPaket.Clear();   // (2026-10-09) istemci kopma nöbeti bu andan itibaren
                // (2026-10-09) YENİDEN BAĞLANMA: lobi koşu boyunca KATILIMA AÇIK kalır (eskiden SetSessionJoinable(false)) — kopan oyuncu
                // davetle / Steam'den / oyunu yeniden açınca geri girebilsin. Kadroda olmayan biri girerse menüde "koşu sürüyor" görür,
                // oyuna alınmaz (yer yalnız kopan oyuncuya ayrılı). Koşu bilgisi lobi verisinde: run / runhost / roster.
                if (!devam)
                {
                    _runId = YeniRunId();
                    _lobby.SetData(LobiRun, _runId.ToString());
                    _lobby.SetData(LobiRoster, KadroDizesi());
                }
                // göçte koşu kimliği + kadro AYNEN kalır (eski host ve gelemeyenler kadroda — geri dönebilsinler)
                _lobby.SetData(LobiRunHost, SteamBootstrap.LocalId.ToString());
                DonusJetonuYaz();
                var bw = BeginWrite();
                bw.ULong(_runId);   // (2026-10-09) koşu kimliği BeginRun'da — lobi verisi Steam üzerinden P2P'den GEÇ gelir
                bw.Byte(ZorlukPaylasim.Aktif);   // (2026-10-11 Zorluk, v25) koşu kademesi — aynı nedenle lobi "zk"ye güvenilmez
                BroadcastEvent(NetMessageType.H2C_BeginRun, bw);
                DurumTemizle();
                SceneLoader.Instance.ReleaseBarrier();
                AllPlayersReady?.Invoke();
            }
            else
            {
                _devamBaslatiliyor = false;
                bool verReject = _versionRejectFrom != 0;
                ulong missing = verReject ? _versionRejectFrom : FirstMissingMember();
                byte reason = verReject ? (byte)1 : (byte)0;
                Debug.LogWarning(verReject
                    ? $"[NetSession] SÜRÜM REDDİ — {SteamName(missing)} v{_versionRejectVer} (biz v{ProtocolVersion}). START iptal."
                    : $"[NetSession] BARRIER TIMEOUT — {SteamName(missing)} yüklenemedi. START iptal.");
                var aw = BeginWrite();
                aw.ULong(missing);
                aw.Byte(reason);            // v7+: iptal nedeni (0=yüklenemedi, 1=sürüm) — eski okuyucular fazlalığı yok sayar
                aw.UShort(_versionRejectVer);
                BroadcastEvent(NetMessageType.H2C_AbortStart, aw); // Hello atmış (yüklenmiş) client'lara ulaşır
                AbortStartLocal(missing, reason, _versionRejectVer);
            }
        }

        bool AllExpectedReady()
        {
            foreach (var m in _expectedMembers)
                if (!_readyMembers.Contains(m)) return false;
            return true;
        }

        /// <summary>(2026-10-13) Hazır olmayan beklenen üyelerden biri lobiden ÇIKTI mı (bariyer tavanı uzadı — boşuna beklemesin).</summary>
        bool BeklenenAyrildi()
        {
            foreach (var m in _expectedMembers)
                if (!_readyMembers.Contains(m) && !_lobby.IsMember(m)) return true;
            return false;
        }

        ulong FirstMissingMember()
        {
            foreach (var m in _expectedMembers)
                if (!_readyMembers.Contains(m)) return m;
            return 0;
        }

        static string SteamName(ulong steamId)
        {
            if (steamId == 0) return "?";
            try { return new Steamworks.Friend(steamId).Name; }
            catch { return steamId.ToString(); }
        }

        // client hazır: netId ata + karşıla + diğerlerine duyur
        void OnHelloMsg(ulong sender, NetReader r)
        {
            if (!IsHost) return;
            if (!_lobby.IsMember(sender)) { Debug.LogWarning($"[NetSession] Lobby üyesi olmayan Hello: {sender}"); return; }
            string bodies = r.ShortString();     // N-1: client'ın karakter seçimi Hello ile gelir
            string operatorId = r.ShortString();
            _readyMembers.Add(sender); // bu client sahnesini yükledi → barrier için HAZIR (HashSet idempotent)
            int mevcut = FindBySteamId(sender);
            if (mevcut >= 0)
            {
                // (2026-10-09) DÖNEN OYUNCU: kopuk kayıt + bu oturumda JoinInProgress gönderilmiş → aynı netId'yle karşıla, dalga arasını beklet.
                // Gövde/operatör KADRODAN (Hello'daki o anki menü seçimi değil — eski operatörün kademeleri yenisine geçmesin).
                if (_players[mevcut].kopuk && _donusIsteyen.Remove(sender))
                {
                    // (aşama 4) kayıt lobi üye verisinden açıldıysa (eski host / göçe yetişemeyen) gövde listesi Hello'dakiyle tamamlanır
                    if (_kadroYeniKayit.Remove(sender))
                    {
                        var kp = _players[mevcut];
                        if (!string.IsNullOrEmpty(bodies)) kp.bodies = bodies;
                        if (string.IsNullOrEmpty(kp.operatorId)) kp.operatorId = operatorId;
                        _players[mevcut] = kp;
                    }
                    DonusWelcomeGonder(sender, mevcut);
                    _donusBekleyen.Add(sender);
                    _donusNabizSonraki = 0f;
                    OLog.Iz($"[NetSession] donen oyuncu sahnesini yukledi: netId={_players[mevcut].netId} — dalga arasi bekleniyor");
                }
                return; // idempotent (paket tekrarı)
            }

            byte id = _nextNetId++;
            // (2026-10-09 aşama 4) koşu ZATEN başladıysa (göçün 60 sn bekleyişine yetişemeyen kadro oyuncusu) normal katılım koşuyu
            // bozmaz: kayıt kopuk açılır, oyuncu dalga arasına kadar bekletilir (dönüş yolu) — bariyerde asılı kalmasın diye nabız gider.
            bool gec = RunAktif && !RunEndedLocal;

            // Welcome: senin netId'in + mevcut oyuncular (yeni gelen hariç herkes; karakter seçimleri dahil)
            var w = BeginWrite();
            w.Byte(id);
            w.Byte((byte)_players.Count);
            for (int i = 0; i < _players.Count; i++) WelcomeKaydi(w, _players[i]);
            _transport.SendEvent(sender, NetMessageType.H2C_Welcome, w);

            // diğer client'lara duyur
            w = BeginWrite();
            w.Byte(id);
            w.ULong(sender);
            w.ShortString(bodies ?? "");
            w.ShortString(operatorId ?? "");
            BroadcastEvent(NetMessageType.H2C_PlayerJoined, w, exceptSteamId: sender);

            AddPlayer(new NetPlayerInfo { netId = id, steamId = sender, isLocal = false, bodies = bodies, operatorId = operatorId, kopuk = gec });
            if (gec)
            {
                PlayerDisconnected?.Invoke(_players[FindBySteamId(sender)]);
                var dw = BeginWrite();
                dw.Byte(id);
                BroadcastEvent(NetMessageType.H2C_PlayerDisconnected, dw);   // diğerlerinde kabuk dalga arasına kadar çekik
                _donusBekleyen.Add(sender);
                _donusNabizSonraki = 0f;
                OLog.Iz($"[NetSession] kosuya gec gelen kadro oyuncusu: netId={id} — dalga arasi bekleniyor");
            }
        }

        void OnLobbyMemberLeft(ulong steamId)
        {
            // (2026-10-09 aşama 4) menüdeyken (kopma sonrası) koşunun host'u lobiden ayrıldı → Steam sahipliği devretti: göç denemesi.
            // Host çökünce client'lar sessizlikle menüye düşer ama Steam'in host'u lobiden düşürmesi daha geç olabilir — o ana kadar
            // DonusDene ölü host'a istek atıp vazgeçmiş olur; bu olay denemeyi yeniden başlatır.
            if (!IsActive && !SoloKosuda && _lobby != null && _lobby.HasLobby &&
                ulong.TryParse(_lobby.GetData(LobiRunHost), out var kosuHostu) && kosuHostu == steamId)
            {
                StartCoroutine(DonusDene());
                return;
            }
            // (2026-09-07) CLIENT DALI: giden HOST ise sessizlik tavanını beklemeden hemen çık.
            // Düzgün çıkış ile çökme aynı handler'dan geldiği için ayırt edilemiyor; bu dal hızlı yolu,
            // HostSessizligiDenetle ise Steam hiç haber vermezse çalışan yavaş yolu kapatıyor.
            if (!IsHost)
            {
                if (Role == SessionRole.Client && IsActive && steamId == HostSteamId && !_hostKaybiBildirildi)
                {
                    _hostKaybiBildirildi = true;
                    Debug.LogWarning("[NetSession] HOST lobiden ayrıldı — lobiye dönülüyor.");
                    BitisNedeni("host lobiden ayrildi");
                    PendingAbortMessage = Outposters.Localization.Loc.Get("mp.abort_lost");
                    DurumHostKoptu();
                    StartCoroutine(AbortRoutine());
                }
                return;
            }
            int idx = FindBySteamId(steamId);
            if (idx < 0) return;
            // (2026-10-09) RUN ORTASI: lobiden çıkan (bilinçli "Ana Menü" de olsa) oyuncunun yuvası korunur — kopuk işaretlenir.
            // Run öncesi (bariyer) ayrılma eskisi gibi kaydı siler.
            if (RunAktif && !RunEndedLocal) { IstemciKoptu(steamId, "lobiden cikti"); return; }   // run bittiyse normal ayrılma
            var w = BeginWrite();
            w.Byte(_players[idx].netId);
            BroadcastEvent(NetMessageType.H2C_PlayerLeft, w);
            RemovePlayerAt(idx);
        }

        // ------------------------------------------------------------------ CLIENT akışı

        /// <summary>(2026-10-09) Oturumsuz bir OYUN koşusu sürüyor (solo) — dönüş/göç onu ezmesin.</summary>
        static bool SoloKosuda => SceneLoader.Instance != null && SceneLoader.Instance.OyunSahnesiYuklu;

        void OnStartGameMsg(ulong sender, NetReader r)
        {
            if (IsActive || SoloKosuda) return;
            if (sender != _lobby.OwnerId) { Debug.LogWarning($"[NetSession] Owner olmayan StartGame: {sender}"); return; }

            // N-3 protokol handshake: sürüm uyuşmazsa sahneyi HİÇ yükleme — lobide temalı hata göster.
            // (Host bizi 30s barrier timeout'u ile eler. v2 öncesi eski build'lerde alan yoktu — garip değer okunur,
            // o da uyuşmazlık sayılır; sonuç aynı: temiz ret.)
            ushort version = r.UShort();
            if (version != ProtocolVersion)
            {
                // (2026-08-27) YÖN farkı: kim eskiyse o güncellenmeli — mesaj bunu net söylesin (kullanıcı isteği).
                string msg = version > ProtocolVersion
                    ? Outposters.Localization.Loc.Format("mp.version_mismatch_you_old", version, ProtocolVersion)
                    : Outposters.Localization.Loc.Format("mp.version_mismatch_host_old", version, ProtocolVersion);
                Debug.LogWarning($"[NetSession] PROTOKOL UYUŞMAZLIĞI: host v{version}, biz v{ProtocolVersion} — START reddedildi.");
                // Host 30 sn körlemesine beklemesin: sürümümüzü bildir (Role henüz Offline → SendEventToHost
                // kullanılamaz, doğrudan transport). v6 host bu tipi tanımaz, sessizce yutar — zararı yok.
                var rw = BeginWrite();
                rw.UShort(ProtocolVersion);
                _transport.SendEvent(sender, NetMessageType.C2H_VersionReject, rw);
                var toast = FindFirstObjectByType<Outposters.Online.UI.ToastView>();
                if (toast != null) toast.Show(msg);
                else PendingAbortMessage = msg; // toast yoksa menü dönüşünde gösterilir
                return;
            }

            string sceneKey = r.ShortString();
            // (2026-10-09 aşama 4) göç kuyruğu: devam baytı + koşu kimliği (eski host'ta yok → Overflowed → normal başlangıç)
            byte devamB = r.Byte();
            ulong devamRun = r.ULong();
            bool devam = !r.Overflowed && devamB != 0 && devamRun != 0;
            if (devam && SceneLoader.Instance != null && SceneLoader.Instance.IsLoading) return;   // menü yükleniyor — host 3 sn'de yeniden yollar
            DevamOturumu = devam;
            if (devam) { _runId = devamRun; _donusDeneniyor = false; JetondanKarakter(devamRun); }
            else SonKontrolNoktasi = null;
            StartCoroutine(ClientJoinRoutine(sender, string.IsNullOrEmpty(sceneKey) ? GameSceneKey : sceneKey));
        }

        void StartGameYolla(ulong member)
        {
            var w = BeginWrite();
            w.UShort(ProtocolVersion);
            w.ShortString(GameSceneKey);
            w.Byte(DevamOturumu ? (byte)1 : (byte)0);   // (aşama 4) göç kuyruğu
            w.ULong(DevamOturumu ? _runId : 0UL);
            _transport.SendEvent(member, NetMessageType.H2C_StartGame, w);
        }

        IEnumerator ClientJoinRoutine(ulong host, string sceneKey, bool donus = false)
        {
            Role = SessionRole.Client;
            HostSteamId = host;
            YenidenBaglanma = donus;
            _hostSonPaket = Time.unscaledTime;
            if (donus)
            {
                SceneLoader.Instance.BarrierBasligi = Outposters.Localization.Loc.Get("mp.rejoin_wait");
                Durum("loading.status.rejoin.label", Outposters.Localization.Loc.Get("loading.status.rejoin"));
            }
            RunEndedLocal = false; // yeni run — önceki run'ın "bitti" bayrağı taşınmasın
            _bitisNedeni = null;
            // (2026-10-28 rdy düzeltmesi) koşu başında kendi "rdy"imi düşür. Eskiden yalnız lobi paneli açılınca düşüyordu: koşu bitince host
            // lobiye ÖNCE dönerse client (hâlâ RunEnd panelinde, rdy=1) HAZIR görünüyor, START açılıyor, client StartGame'i oyun sahnesi
            // yüklü diye yutuyor ve başlatma bariyer tavanında "enfekte oldu" ile iptal oluyordu. Artık her koşu temiz başlar: dönüşte
            // oyuncu bunker lobisinde yeniden HAZIR der.
            _lobby?.HaziriDusur();
            OLog.Iz($"[NetSession] CLIENT katiliyor: host={host} sahne={sceneKey}"); // K1 kilometre taşı (tek satır, t=)

            // (2026-10-28) SceneLoader YÜKLEMEDEYKEN (bunker/menü daha açılıyor) LoadGame "zaten yükleme var" deyip DÖNER; aşağıdaki bekleme
            // döngüsü o yükleme bitince sürer ve Hello OYUN SAHNESİ YÜKLENMEDEN giderdi. Önce süren yükleme bitsin (tavanlı — asılı kalma).
            float yt0 = Time.unscaledTime;
            while (SceneLoader.Instance.IsLoading && Time.unscaledTime - yt0 < 30f) yield return null;

            // BARRIER-HOLD: sahnem yüklenip hazır olunca loading AÇIK kalır (BeginRun/Abort bekler).
            SceneLoader.Instance.LoadGame(sceneKey, solo: false, holdAtBarrier: true);
            while (!SceneLoader.Instance.IsAtBarrier && SceneLoader.Instance.IsLoading) yield return null;

            // "sahnem yüklendi, hazırım" + karakter seçimim (N-1: kabuk görselleri doğru gövdeyle kurulsun)
            var hello = BeginWrite();
            hello.ShortString(SelectedCharacter.Bodies ?? "");
            hello.ShortString(SelectedCharacter.OperatorId ?? "");
            SendEventToHost(NetMessageType.C2H_Hello, hello);
            _hostSonPaket = Time.unscaledTime;   // (2026-10-09) host kopuk oyuncuya Hello'dan ÖNCE hiç yazmaz — nabız saati buradan başlar

            // BeginRun (OnBeginRunMsg) → barrier açılır + run; Abort (OnAbortStartMsg) → lobiye dön.
            // Emniyet: bu sürede karar gelmezse (host koptu) lobiye dön, asılı kalma.
            float t0 = Time.unscaledTime;
            // (2026-10-09) dönen oyuncu dalga arasını bekler (dakikalar sürebilir) — süre yerine host'un nabzına bakılır (H2C_RejoinWait 3 sn'de bir)
            float tavan = donus ? DonusBeklemeTavani : (DevamOturumu ? GocBeklemeSuresi + 20f : ClientBarrierTimeout);
            _donusNabziGeldi = false;
            while (Role == SessionRole.Client && SceneLoader.Instance.IsAtBarrier &&
                   Time.unscaledTime - t0 < (_donusNabziGeldi ? DonusBeklemeTavani : tavan) &&
                   (!(donus || _donusNabziGeldi) || Time.unscaledTime - _hostSonPaket < DonusNabizTavani))
                yield return null;
            SceneLoader.Instance.BarrierBasligi = null;

            if (Role == SessionRole.Client && SceneLoader.Instance.IsAtBarrier)
            {
                Debug.LogWarning("[NetSession] CLIENT barrier timeout — host'tan karar gelmedi, lobiye dönülüyor.");
                DurumTemizle();
                BitisNedeni("client bariyer zaman asimi");
                PendingAbortMessage = Outposters.Localization.Loc.Get("mp.abort_lost");
                StartCoroutine(AbortRoutine());
            }
        }

        // client: host "herkes hazır" dedi → barrier aç + run başlat
        void OnBeginRunMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            RunAktif = true;   // (2026-10-09)
            // koşu kimliği: önce BeginRun yükü, yoksa lobi verisi; başarısız okuma doğru değeri SİLMEZ
            ulong kosu = r.ULong();
            if (!r.Overflowed && kosu != 0) _runId = kosu;
            else if (ulong.TryParse(_lobby.GetData(LobiRun), out var lobiKosu) && lobiKosu != 0) _runId = lobiKosu;
            if (_runId == 0) Debug.LogWarning("[NetSession] BeginRun: kosu kimligi alinamadi — yeniden baglanma/goc bu kosuda calismaz");
            byte zorluk = r.Byte();   // (2026-10-11 Zorluk, v25) koşu kademesi — AllPlayersReady'den ÖNCE (oyun katmanı hazır görsün); yoksa Normal
            ZorlukPaylasim.AktifAyarla(r.Overflowed ? 0 : zorluk, "BeginRun");
            DonusJetonuYaz();
            SceneLoader.Instance.BarrierBasligi = null;
            DurumTemizle();
            SceneLoader.Instance.ReleaseBarrier();
            AllPlayersReady?.Invoke();
            // Host nöbeti ANCAK ŞİMDİ silahlanır: bundan sonra host 10-15 Hz snapshot yollar, sessizlik anlamlı.
            _hostNobetiSilahli = true; _hostSonPaket = Time.unscaledTime;
            OLog.Iz("[NetSession] BeginRun alindi: run basliyor");
        }

        // client: host START'ı iptal etti (biri yüklenemedi) → temalı mesaj + lobiye dön
        void OnAbortStartMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            ulong missing = r.ULong();
            byte reason = r.Byte();            // v7+ alanları — eski format/kısa payload'da Overflowed → 0'a düşer
            ushort otherVer = r.UShort();
            if (r.Overflowed) { reason = 0; otherVer = 0; }
            AbortStartLocal(missing, reason, otherVer);
        }

        // START iptali (host+client ortak): temalı mesaj kaydet → oyun sahnesinden lobiye dön.
        // reason 1 = sürüm uyuşmazlığı (otherVer = o oyuncunun sürümü) — "enfekte oldu" teması YANLIŞ yönlendiriyordu.
        void AbortStartLocal(ulong missing, byte reason = 0, ushort otherVer = 0)
        {
            BitisNedeni(reason == 1 ? "baslatma iptal (surum uyusmazligi)" : "baslatma iptal (oyuncu yuklenemedi)");
            PendingAbortMessage = reason == 1
                ? Outposters.Localization.Loc.Format("mp.abort_version", SteamName(missing), otherVer, ProtocolVersion)
                : Outposters.Localization.Loc.Format("mp.abort_infected", SteamName(missing));
            StartCoroutine(AbortRoutine());
        }

        // (2026-08-27) host: uyuşmayan client sürümünü bildirdi — barrier döngüsü erken-iptal dalına düşer.
        ulong _versionRejectFrom; ushort _versionRejectVer;
        void OnVersionRejectMsg(ulong sender, NetReader r)
        {
            if (!IsHost) return;
            ushort theirVer = r.UShort();
            if (r.Overflowed || _versionRejectFrom != 0) return; // ilk red yeter (mesaj tek oyuncuyu anar)
            _versionRejectFrom = sender; _versionRejectVer = theirVer;
        }

        IEnumerator AbortRoutine()
        {
            SceneLoader.Instance.ReleaseBarrier();                         // barrier'da bekliyorsa çık, load tamamlansın
            while (SceneLoader.Instance.IsLoading) yield return null;      // oyun sahnesi yüklemesi bitsin
            EndLocal();                                                    // oturumu kapat (bridge'ler temizlenir)
            SceneLoader.Instance.ReturnToMainMenu();                       // oyun sahnesi unload → menü/lobi
            // (2026-10-09) bağlantı koptuysa lobide kalırız (bilinçli çıkış değil) — koşu sürüyorsa otomatik geri dönmeyi dene
            if (_lobby != null && _lobby.HasLobby) StartCoroutine(DonusDene());
            // (2026-10-16) internet/Steam kopması lobiyi de düşürür (OnLocalLeftLobby) → lobisiz menüdeyiz; eskiden burada hiçbir şey
            // denenmiyordu (jeton yalnız oyun AÇILIŞINDA okunuyordu). Jetonla lobiye geri girmeyi dene; Steam ölüyse ReadyChanged yakalar.
            else StartCoroutine(SogukAcilisDonusu());
        }

        void OnWelcomeMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            LocalNetId = r.Byte();
            int count = r.Byte();
            for (int i = 0; i < count; i++)
            {
                byte id = r.Byte();
                ulong steamId = r.ULong();
                string bodies = r.ShortString();
                string operatorId = r.ShortString();
                bool kopuk = r.Byte() != 0;   // v24
                if (steamId == SteamBootstrap.LocalId)
                {
                    // (2026-10-09) DÖNÜŞ: host kadrodaki kaydımızı da yollar — koşuya HANGİ karakterle başladıysak onunla dönülür
                    // (menüde seçim değiştiyse eski operatörün kademeleri yenisine geçmesin). Lokal sistemler SelectedCharacter okur.
                    if (YenidenBaglanma && !string.IsNullOrEmpty(bodies)) SelectedCharacter.Bodies = bodies;
                    if (YenidenBaglanma && !string.IsNullOrEmpty(operatorId)) SelectedCharacter.OperatorId = operatorId;
                    continue;
                }
                AddPlayer(new NetPlayerInfo { netId = id, steamId = steamId, isLocal = false, bodies = bodies, operatorId = operatorId, kopuk = kopuk });
            }
            AddPlayer(new NetPlayerInfo
            {
                netId = LocalNetId, steamId = SteamBootstrap.LocalId, isLocal = true,
                bodies = SelectedCharacter.Bodies, operatorId = SelectedCharacter.OperatorId,
            });
            SessionStarted?.Invoke();
            OLog.Iz($"[NetSession] Welcome: netId={LocalNetId} mevcut {count} oyuncu");
        }

        void OnPlayerJoinedMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            byte id = r.Byte();
            ulong steamId = r.ULong();
            string bodies = r.ShortString();
            string operatorId = r.ShortString();
            AddPlayer(new NetPlayerInfo { netId = id, steamId = steamId, isLocal = false, bodies = bodies, operatorId = operatorId });
        }

        void OnPlayerLeftMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            byte id = r.Byte();
            for (int i = 0; i < _players.Count; i++)
                if (_players[i].netId == id) { RemovePlayerAt(i); return; }
        }

        void OnEndSessionMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;

            // BUG 5b — RUN BİTMİŞSE (RunEndEvent yayınlandı; RunEnd paneli açık, timeScale=0) host'un çıkışı
            // oturumu GEÇERSİZ yapmaz: snapshot/host mesajları kesilecek ama run zaten bitti, host'a ihtiyaç yok.
            // Oyuncuyu panelden KOPARMA — oturumu sessizce kapat, oyuncu KENDİ menü tuşuyla (M) çıkar.
            // RunEndController SessionEnded'ı dinleyip panelde "host ayrıldı" bilgisini gösterir.
            // BAYAT-STATE NOTU: reliable kanal aynı frame'de birden çok mesajı ART ARDA dispatch eder — bu bayrak
            // yine de güvenli çünkü H2C_RunEnd aynı reliable kanalda EndSession'dan ÖNCE gönderilir/işlenir ve
            // handler zinciri (NetGameBridge → CombatFeed → RunEndController.OnRunEnd) SENKRON set eder.
            if (RunEndedLocal)
            {
                BitisNedeni("host oturumu kapatti (run bitmisti)");
                EndLocal();
                return;
            }

            // RUN ORTASI: oturum gerçekten geçersiz (host dünyayı götürdü). Yalnız EndLocal çağırmak client'ı ÖLÜ
            // dünyada bırakıyordu (2026-08-11 playtest — host menüde, client sahnede PlayerState spam'i).
            // AbortRoutine EndLocal'i kendisi çağırır (çift SessionEnded yok) ve lobiye döndürür. Client'ın
            // RunEnd overlay'i timeScale=0 bırakmış olabilir → 1'e çek (render/UI durumu, sim dt değil).
            BitisNedeni("host oturumu kapatti (run ortasi)");
            PendingAbortMessage = Outposters.Localization.Loc.Get("mp.session_ended");
            Time.timeScale = 1f;
            StartCoroutine(AbortRoutine());
        }

        void OnLocalLeftLobby()
        {
            if (!IsActive) return;
            // (2026-10-09) H4: lobiden İSTEMEDEN düştük (Steam bağlantısı öldü: SteamBootstrap.LoseConnection → lobi yerel temizliği →
            // LobbyLeft). Eskiden yalnız EndLocal çağrılıyordu → oyuncu ölü bir dünyada kalıyordu (rol Offline, nöbet de çalışmıyor;
            // host'ta ise kabuklar silinip dalga tek başına akmaya devam ediyordu). Run ortasıysa menüye dön. Bilinçli çıkışlar
            // (LeaveSessionAsClient / EndSession) bu bayrağı önceden kurar: onların çağıranı menü dönüşünü zaten yapıyor.
            if (!_bilincliCikis && RunAktif && !RunEndedLocal)
            {
                BitisNedeni("lobi baglantisi koptu (steam)");
                PendingAbortMessage = Outposters.Localization.Loc.Get("mp.abort_lost");
                DurumBenKoptum();
                StartCoroutine(AbortRoutine());
                return;
            }
            BitisNedeni("lobiden cikildi"); EndLocal();
        }

        bool _bilincliCikis;   // (2026-10-09) LeaveSessionAsClient/EndSession sürüyor — LobbyLeft'i "Steam koptu" sanma
        bool _gocIcinCikis;    // (2026-10-09 aşama 4) host koşu ortasında çıkıyor — lobi koşu verisi silinmesin

        /// <summary>Host oturumu bitirir (menüye dönüş). Client'lara duyurulur.</summary>
        public void EndSession()
        {
            _bilincliCikis = true;
            // (2026-10-09 aşama 4) koşu ORTASINDA host menüye çıkıyor ve bağlı oyuncu var → oturumu bitirme, HOSTLUK DEVREDİLSİN:
            // lobiden ayrıl (Steam yeni sahip seçer) → client'lar host kaybını görür → yeni sahip kontrol noktasından sürdürür.
            if (IsHost && RunAktif && !RunEndedLocal && BagliOyuncuSayisi > 1)
            {
                _gocIcinCikis = true;
                BitisNedeni("host kosu ortasinda cikti — hostluk devrediliyor");
                EndLocal();
                _lobby?.Leave();
                return;
            }
            if (IsHost) BroadcastEvent(NetMessageType.H2C_EndSession, BeginWrite());
            BitisNedeni(IsHost ? "host oturumu bitirdi" : "EndSession");
            EndLocal();
        }

        /// <summary>BUG 5a — CLIENT menüye döndü: YALNIZ kendisi ayrılır, oturum başkaları için sürer.
        /// Yeni bir mesaj/sistem YOK — mevcut player-left akışı kullanılır: Facepunch lobby Leave →
        /// Steam host'ta OnLobbyMemberLeave tetikler → host H2C_PlayerLeft yayınlar + kabuğumuz despawn olur.
        /// Lokal taraf: _lobby.Leave() SENKRON LobbyLeft yayınlar → OnLocalLeftLobby → EndLocal (oturum kapanır);
        /// alttaki EndLocal çağrısı yalnız emniyettir (lobby zaten yoktuysa) ve idempotent guard'a takılır.</summary>
        /// <summary>
        /// CLIENT menüden ayrılıyor. <paramref name="lobidenCikma"/> = true iken Steam lobisi KORUNUR:
        /// takım birlikte kalır, herkes yeniden hazır deyince host tekrar başlatabilir.
        ///
        /// (2026-09-07) NEDEN PARAMETRE: eskiden KOŞULSUZ <c>_lobby.Leave()</c> vardı, yani run bittikten
        /// sonra menüye dönen client takımdan da düşüyordu ve her tur için baştan davet gerekiyordu —
        /// oturum başına en çok oyuncu kaybedilen yer burasıydı. Run ORTASINDA çıkmak hâlâ "takımdan
        /// ayrılıyorum" demektir (host'un bunu öğrenme yolu lobi MemberLeft akışıdır), o yüzden varsayılan
        /// eski davranış olarak bırakıldı; kararı çağıran veriyor.
        /// </summary>
        public void LeaveSessionAsClient(bool lobidenCikma = false)
        {
            if (Role != SessionRole.Client) return;
            _bilincliCikis = true;                         // (2026-10-09) LobbyLeft'i "Steam koptu" sanma (OnLocalLeftLobby)
            BitisNedeni("client menuye dondu");          // _lobby.Leave → LobbyLeft → EndLocal senkron koşar: önce yaz
            if (!lobidenCikma) _lobby?.Leave();
            EndLocal();
        }

        void EndLocal()
        {
            if (Role != SessionRole.Offline)
            {
                try { OturumKapaniyor?.Invoke(); }
                catch (Exception e) { Debug.LogWarning("[NetSession] OturumKapaniyor dinleyicisi hata: " + e.Message); }
            }
            _hostSonPaket = 0f; _hostKaybiBildirildi = false; _hostNobetiSilahli = false; // host nöbeti bir sonraki oturumda sıfırdan
            // (2026-10-09) yeniden bağlanma: bilinçli çıkış ya da koşu bittiyse jeton silinir; kopmada KALIR (oyun yeniden açılınca dönülür)
            if (_bilincliCikis || RunEndedLocal) DonusJetonuSil();
            // (aşama 4) hostluk devrediliyorsa koşu bilgisi lobide KALIR (yeni sahip okur)
            if (Role == SessionRole.Host && _lobby != null && !_gocIcinCikis)
            { _lobby.SetData(LobiRun, ""); _lobby.SetData(LobiRunHost, ""); _lobby.SetData(LobiRoster, ""); }
            if (RunEndedLocal) SonKontrolNoktasi = null;   // koşu bitti → sürdürülecek bir şey yok
            _gocIcinCikis = false; _devamBaslatiliyor = false; _kadroYeniKayit.Clear(); DevamOturumu = false;
            _donusIsteyen.Clear(); _donusBekleyen.Clear(); DonusPenceresiAcik = false; YenidenBaglanma = false; _runId = 0;
            RunAktif = false; _istemciSonPaket.Clear(); _bilincliCikis = false;   // (2026-10-09) kopma yuvası / istemci nöbeti
            _hostKendiKoptu = false; _hostCevrimdisiSure = 0f;                     // (2026-10-16) host çevrimdışı nöbeti
            _lobby?.SetSessionJoinable(true); // oturum bitti — lobi yeniden katilima acilsin (owner degilsek no-op)
            string neden = _bitisNedeni ?? "belirsiz"; _bitisNedeni = null; // idempotent dalda da tüket (bayat neden sızmasın)
            if (Role == SessionRole.Offline) return; // idempotent: LobbyLeft + explicit çağrı çifti SessionEnded'ı İKİ kez yakmasın
            Role = SessionRole.Offline;
            _players.Clear();
            _expectedMembers.Clear();
            _readyMembers.Clear();
            _nextNetId = 1;
            LocalNetId = 0;
            HostSteamId = 0;
            SessionEnded?.Invoke();
            OLog.Iz("[NetSession] oturum bitti: neden=" + neden); // K1 kilometre taşı — kopma nedeni dahil
        }

        // ------------------------------------------------------------------ YENİDEN BAĞLANMA (2026-10-09, aşama 2a)
        // AKIŞ: kopan oyuncu lobide kalır (P2P koptu) ya da lobiye geri girer (davet / Steam / oyunu yeniden açınca disk jetonu) →
        // lobi verisinde koşu sürüyor ve kadrodaysa C2H_RejoinRequest → host aynı yuvayı doğrular → H2C_JoinInProgress → client sahneyi
        // yükler, Hello yollar → host aynı netId'yle Welcome (kendisi hariç, kopuk bayraklı) → dalga arası penceresine kadar bariyerde
        // bekler (host 3 sn'de bir nabız) → pencere açılınca host: kayıt bağlı + diğerlerine PlayerReconnected + PeerRejoined (köprüler
        // dünya durumunu yollar) + BeginRun → oyuncu koşuya girer. Karakter paketi (silah/perk/kademe) aşama 2b.

        const string LobiRun = "run", LobiRunHost = "runhost", LobiRoster = "roster";
        const float DonusBeklemeTavani = 900f;   // dalga + boss + laptop kapısı uzun sürebilir; asıl kesici nabız
        const float DonusNabizTavani = 20f;      // bu süre host'tan nabız gelmezse bekleme bırakılır
        ulong _runId;
        readonly HashSet<ulong> _donusIsteyen = new();    // host: JoinInProgress gönderilenler (Hello bekleniyor)
        readonly HashSet<ulong> _donusBekleyen = new();   // host: Hello'su geldi, dalga arası bekleniyor
        float _donusNabizSonraki;
        float _donusTemizlikSonraki;
        readonly List<ulong> _donusTmp = new List<ulong>(4);
        bool _donusDeneniyor;
        ulong _sogukDonusRunId;   // client: oyun açılışında jetonla girilen lobinin beklenen koşusu

        static ulong YeniRunId()
        {
            var b = Guid.NewGuid().ToByteArray();
            ulong v = BitConverter.ToUInt64(b, 0);
            return v == 0 ? 1UL : v;
        }

        string KadroDizesi()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < _players.Count; i++) { if (i > 0) sb.Append(';'); sb.Append(_players[i].steamId); }
            return sb.ToString();
        }

        bool KadrodaMi(ulong steamId)
        {
            string kadro = _lobby != null ? _lobby.GetData(LobiRoster) : "";
            if (string.IsNullOrEmpty(kadro)) return false;
            foreach (var parca in kadro.Split(';')) if (ulong.TryParse(parca, out var id) && id == steamId) return true;
            return false;
        }

        void WelcomeKaydi(NetWriter w, NetPlayerInfo p)
        {
            w.Byte(p.netId);
            w.ULong(p.steamId);
            w.ShortString(p.bodies ?? "");
            w.ShortString(p.operatorId ?? "");
            w.Byte(p.kopuk ? (byte)1 : (byte)0);   // v24
        }

        void DonusWelcomeGonder(ulong sender, int idx)
        {
            var w = BeginWrite();
            w.Byte(_players[idx].netId);
            w.Byte((byte)_players.Count);   // KENDİSİ DAHİL — client kendi kaydını yerel karakter seçimine uygular (uzak kabuk açmaz)
            for (int i = 0; i < _players.Count; i++) WelcomeKaydi(w, _players[i]);
            _transport.SendEvent(sender, NetMessageType.H2C_Welcome, w);
        }

        // HOST: dönüş isteği
        void OnRejoinRequestMsg(ulong sender, NetReader r)
        {
            if (!IsHost) return;
            ushort ver = r.UShort();
            ulong run = r.ULong();
            // (aşama 4) göç başlatılıyor: kadro oyuncusu StartGame'i kaçırmış olabilir → yeniden yolla (red YOK — jetonunu silmesin)
            if (_devamBaslatiliyor)
            {
                if (run == _runId && KadrodaMi(sender) && _lobby.IsMember(sender) && !_readyMembers.Contains(sender))
                {
                    _expectedMembers.Add(sender);   // soğuk açılışla sonradan lobiye giren kadro oyuncusu da beklensin
                    StartGameYolla(sender);
                }
                return;
            }
            if (!RunAktif || RunEndedLocal || run == 0 || run != _runId) { DonusReddet(sender, 1); return; }
            if (ver != ProtocolVersion) { DonusReddet(sender, 2); return; }
            int idx = FindBySteamId(sender);
            // (aşama 4) göçlü oturumda kaydı olmayan KADRO oyuncusu (eski host / göçe yetişemeyen): kopuk kayıt aç, dönüş yolundan al
            if (idx < 0 && KadrodaMi(sender)) idx = KadroYeniOyuncu(sender);
            if (idx < 0 || _players[idx].isLocal) { DonusReddet(sender, 3); return; }
            // host bizi henüz kopuk saymadıysa (client 6 sn'de çıktı, host nöbeti 8 sn) şimdi say — eski kabuk/oturum temizlensin
            if (!_players[idx].kopuk) IstemciKoptu(sender, "yeniden baglanma istegi (eski oturum acikti)");
            _donusIsteyen.Add(sender);
            _donusBekleyen.Remove(sender);
            var w = BeginWrite();
            w.UShort(ProtocolVersion);
            w.ShortString(GameSceneKey);
            w.ULong(_runId);
            _transport.SendEvent(sender, NetMessageType.H2C_JoinInProgress, w);
            OLog.Iz($"[NetSession] yeniden baglanma istegi kabul: netId={_players[idx].netId} — sahne yukleniyor");
        }

        void DonusReddet(ulong sender, byte neden)
        {
            var w = BeginWrite();
            w.Byte(neden);
            _transport.SendEvent(sender, NetMessageType.H2C_RejoinRefused, w);
            OLog.Iz($"[NetSession] yeniden baglanma reddedildi: {sender} neden={neden}");
        }

        // HOST: her kare — bekleyenlere nabız, dalga arası açıksa içeri al
        void DonusleriIsle()
        {
            if (!IsHost || _donusBekleyen.Count == 0) return;
            if (!RunAktif || RunEndedLocal) { _donusBekleyen.Clear(); return; }
            float simdi = Time.unscaledTime;
            // beklerken lobiden de çıkan (oyunu kapattı) bekleyen: ölü eşe BeginRun yollayıp kabuğu boşuna açma (3 sn'de bir — Steam üye taraması)
            if (simdi >= _donusTemizlikSonraki)
            {
                _donusTemizlikSonraki = simdi + 3f;
                _donusTmp.Clear();
                foreach (var id in _donusBekleyen) if (!_lobby.IsMember(id)) _donusTmp.Add(id);
                for (int i = 0; i < _donusTmp.Count; i++) _donusBekleyen.Remove(_donusTmp[i]);
                if (_donusBekleyen.Count == 0) return;
            }
            if (DonusPenceresiAcik)
            {
                _donusTmp.Clear();
                foreach (var id in _donusBekleyen) _donusTmp.Add(id);
                for (int i = 0; i < _donusTmp.Count; i++) DonusuTamamla(_donusTmp[i]);
                return;
            }
            if (simdi < _donusNabizSonraki) return;
            _donusNabizSonraki = simdi + 3f;
            foreach (var id in _donusBekleyen)
            {
                var w = BeginWrite();
                w.Byte(0);   // dalga sürüyor — arasını bekle
                w.Byte(MevcutDalgaKancasi != null ? MevcutDalgaKancasi() : (byte)0);   // (2026-10-18) dalga no — eski client okumaz (geriye uyumlu ek)
                _transport.SendEvent(id, NetMessageType.H2C_RejoinWait, w);
            }
        }

        void DonusuTamamla(ulong steamId)
        {
            _donusBekleyen.Remove(steamId);
            int idx = FindBySteamId(steamId);
            if (idx < 0 || !_players[idx].kopuk) return;
            var p = _players[idx];
            p.kopuk = false;
            _players[idx] = p;
            _istemciSonPaket[steamId] = Time.unscaledTime;
            var w = BeginWrite();
            w.Byte(p.netId);
            BroadcastEvent(NetMessageType.H2C_PlayerReconnected, w, exceptSteamId: steamId);
            PlayerReconnected?.Invoke(p);                 // host köprüleri: kabuğu geri aç
            PeerRejoined?.Invoke(steamId, p.netId);       // köprüler dünya durumunu dönene yollar (SENKRON, BeginRun'dan önce)
            var bw = BeginWrite();
            bw.ULong(_runId);
            bw.Byte(ZorlukPaylasim.Aktif);   // (2026-10-11 Zorluk, v25) dönen oyuncu koşunun kademesini alır
            _transport.SendEvent(steamId, NetMessageType.H2C_BeginRun, bw);
            OLog.Iz($"[NetSession] oyuncu koşuya geri dondu: netId={p.netId} (bagli {BagliOyuncuSayisi}/{_players.Count})");
        }

        // CLIENT: takım arkadaşı geri döndü
        void OnPlayerReconnectedMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            byte id = r.Byte();
            for (int i = 0; i < _players.Count; i++)
            {
                if (_players[i].netId != id || !_players[i].kopuk) continue;
                var p = _players[i];
                p.kopuk = false;
                _players[i] = p;
                PlayerReconnected?.Invoke(p);
                OLog.Iz($"[NetSession] takim arkadasi geri dondu: netId={id}");
                return;
            }
        }

        // CLIENT (Role=Offline, lobide): host "sahneyi yükle, koşuya dön" dedi
        void OnJoinInProgressMsg(ulong sender, NetReader r)
        {
            // yalnız gerçekten dönmeye çalışırken (geç gelen yanıt menüden başlatılan solo koşuyu ezmesin)
            if (IsActive || SoloKosuda || !_donusDeneniyor || _lobby == null || sender != _lobby.OwnerId) return;
            ushort ver = r.UShort();
            string sceneKey = r.ShortString();
            ulong run = r.ULong();
            if (ver != ProtocolVersion)
            {
                Toast(Outposters.Localization.Loc.Format("mp.version_mismatch_host_old", ver, ProtocolVersion));
                return;
            }
            _donusDeneniyor = false;
            _runId = run;
            JetondanKarakter(run);   // karakter görseli/operatör sahne açılışında SelectedCharacter'dan kurulur — Welcome'dan önce
            OLog.Iz($"[NetSession] kosuya geri donuluyor: host={sender} run={run}");
            StartCoroutine(ClientJoinRoutine(sender, string.IsNullOrEmpty(sceneKey) ? GameSceneKey : sceneKey, donus: true));
        }

        // nabız: OnPacketFrom zaten _hostSonPaket'i tazeledi. Geç gelen (normal katılımla bariyerde bekleyen) oyuncu da nabız alır →
        // bariyer zaman aşımı dönüş kuralına geçer (dalga arasını bekler).
        bool _donusNabziGeldi;
        void OnRejoinWaitMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            _donusNabziGeldi = true;
            r.Byte();
            byte dalga = r.Byte();   // (2026-10-18) eski host yollamaz → Overflowed → genel metin kalır
            if (!r.Overflowed && dalga > 0 && dalga != _donusSonDalga)
            {
                _donusSonDalga = dalga;
                Durum("loading.status.rejoin.label", Outposters.Localization.Loc.Format("loading.status.rejoin_wave", dalga));
            }
        }
        byte _donusSonDalga;

        void OnRejoinRefusedMsg(ulong sender, NetReader r)
        {
            if (IsActive) return;
            byte neden = r.Byte();
            _donusDeneniyor = false;
            if (neden == 1) DonusJetonuSil();   // koşu bitmiş — jeton bayat
            Toast(Outposters.Localization.Loc.Get("mp.rejoin_refused"));
            OLog.Iz($"[NetSession] yeniden baglanma reddedildi: neden={neden}");
        }

        void OnLobbyEnteredDonus()
        {
            if (!IsActive) StartCoroutine(DonusDene());
        }

        /// <summary>CLIENT: lobide koşu sürüyor ve kadrodaysam host'a dönüş isteği yolla (sahne yüklemesi bitince; birkaç deneme).
        /// Kadroda değilsem (koşu sürerken lobiye giren yeni biri) yalnız "koşu sürüyor" bilgisi.</summary>
        IEnumerator DonusDene()
        {
            if (_donusDeneniyor) yield break;
            _donusDeneniyor = true;
            float t0 = Time.unscaledTime;
            while (Time.unscaledTime - t0 < 20f && (SceneLoader.Instance == null || SceneLoader.Instance.IsLoading)) yield return null;
            yield return new WaitForSecondsRealtime(1f);   // lobi verisi Steam'den gelsin
            ulong sogukRun = _sogukDonusRunId; _sogukDonusRunId = 0;
            bool istekGitti = false;
            int deneme = 0;
            bool gocBildirildi = false;
            float bitis = Time.unscaledTime + GocBeklemeSuresi + 20f;   // göçte yeni host'un hazırlanmasını da kapsar
            while (_donusDeneniyor && Time.unscaledTime < bitis)
            {
                if (IsActive || SoloKosuda || _lobby == null || !_lobby.HasLobby) break;
                if (!ulong.TryParse(_lobby.GetData(LobiRun), out ulong run) || run == 0) break;   // koşu yok
                ulong runHost = ulong.TryParse(_lobby.GetData(LobiRunHost), out var rh) ? rh : 0;
                ulong ben = SteamBootstrap.LocalId;
                if (!KadrodaMi(ben))
                {
                    if (runHost != 0 && _lobby.OwnerId == runHost) Toast(Outposters.Localization.Loc.Get("mp.run_in_progress"));
                    else if (_lobby.OwnerId == ben) KosuVerisiniTemizle("sahip kadroda degil");   // koşu sürdürülemez
                    break;
                }
                if (sogukRun != 0 && run != sogukRun) break;   // jetondaki koşu bitmiş, lobide yenisi var
                // (2026-10-09 aşama 4) HOST GÖÇÜ: koşunun host'u lobiden ayrıldı (Steam sahipliği başkasına geçirdi).
                if (runHost == 0 || _lobby.OwnerId != runHost)
                {
                    if (_lobby.OwnerId == ben)
                    {
                        var kn = SonKontrolNoktasi;
                        if (kn != null && kn.runId == run) { GocBaslat(run); break; }
                        OLog.Iz($"[NetSession] GOC: lobi sahibi oldum ama bu kosunun kontrol noktasi yok (run={run}) — kosu surdurulemiyor");
                        KosuVerisiniTemizle("kontrol noktasi yok");
                        Toast(Outposters.Localization.Loc.Get("mp.session_ended"));
                        break;
                    }
                    if (!gocBildirildi) { gocBildirildi = true; Toast(Outposters.Localization.Loc.Get("mp.migration_wait")); }
                    if (_lobby.OwnerId != 0) Durum("loading.status.host_lost.label", Outposters.Localization.Loc.Format("loading.status.migration_other", UyeAdi(_lobby.OwnerId)));
                    yield return new WaitForSecondsRealtime(1f);   // yeni sahip runhost'u yazana kadar bekle
                    continue;
                }
                if (runHost == ben)
                {
                    // koşunun host'u benim ama oturumum yok. (2026-10-16) Lobi sahibi de hâlâ bensem (Steam kısa kopup döndü, lobi beni
                    // düşürmedi → takım göç edemedi, "host bekleniyor"da asılı) koşuyu kendi kontrol noktamdan sürdür — göçle aynı yol.
                    var kn = SonKontrolNoktasi;
                    if (_lobby.OwnerId == ben && kn != null && kn.runId == run) { GocBaslat(run); break; }
                    break;
                }
                if (deneme >= 6) break;
                if (deneme == 0 && !gocBildirildi) Toast(Outposters.Localization.Loc.Get("mp.rejoin_trying"));
                deneme++;
                istekGitti = true;
                var w = BeginWrite();
                w.UShort(ProtocolVersion);
                w.ULong(run);
                _transport.SendEvent(runHost, NetMessageType.C2H_RejoinRequest, w);   // Role Offline → doğrudan taşıma
                yield return new WaitForSecondsRealtime(3f);
            }
            // soğuk açılışta yalnız dönmek için girdiğimiz lobi: dönülecek koşu yoksa lobide asılı bırakma
            if (sogukRun != 0 && !istekGitti && !IsActive && _lobby != null && _lobby.HasLobby)
            {
                DonusJetonuSil();
                OLog.Iz("[NetSession] jetondaki kosu artik yok — lobiden cikiliyor");
                Toast(Outposters.Localization.Loc.Get("mp.rejoin_refused"));
                _lobby.Leave();
            }
            // (2026-10-16) istek gitti ama host ne kabul ne ret yolladı (P2P henüz kurulamadı / host meşgul): eskiden SESSİZCE vazgeçiliyordu
            // — oyuncu menüde hiçbir şey görmüyordu. Jeton durur → ana menü "KOŞUYA DÖN" ile elle yeniden denenir.
            else if (istekGitti && _donusDeneniyor && !IsActive)
            {
                OLog.Iz("[NetSession] yeniden baglanma: host yanit vermedi — elle yeniden denenebilir");
                Toast(Outposters.Localization.Loc.Get("mp.rejoin_no_answer"));
            }
            _donusDeneniyor = false;
            if (!IsActive) DurumTemizle();   // (2026-10-18) dönüş/göç olmadı → bayat durum mesajı sonraki yüklemeye taşınmasın
        }

        const float GocBeklemeSuresi = 60f;   // karar: göçte oyuncular en çok 60 sn beklenir

        /// <summary>Lobi sahibiyken sürdürülemeyen koşunun lobi verisini sil — üyeler "göç bekleniyor"da asılı kalmasın, yeni girenler
        /// "koşu sürüyor" görmesin.</summary>
        void KosuVerisiniTemizle(string neden)
        {
            if (_lobby == null || !_lobby.IsLocalOwner) return;
            _lobby.SetData(LobiRun, ""); _lobby.SetData(LobiRunHost, ""); _lobby.SetData(LobiRoster, "");
            DonusJetonuSil();
            OLog.Iz("[NetSession] lobi kosu verisi temizlendi: " + neden);
        }
        bool _devamBaslatiliyor;
        readonly HashSet<ulong> _kadroYeniKayit = new();

        /// <summary>(2026-10-09 aşama 4) HOST GÖÇÜ — koşunun host'u lobiden ayrıldı, Steam sahipliği BANA geçti ve elimde bu koşunun
        /// kontrol noktası var: koşuyu ben sürdürürüm. Lobi verisinde runhost = ben (diğerleri bunu görünce beklemeyi bırakır),
        /// kadrodaki üyelere devam bayraklı StartGame. Dünya kontrol noktasından, herkesin karakteri kendi paketinden gelir.</summary>
        void GocBaslat(ulong run)
        {
            if (IsActive) return;
            OLog.Iz($"[NetSession] HOST GOCU: kosu {run} bu makinede surduruluyor ({SonKontrolNoktasi})");
            JetondanKarakter(run);
            _lobby.SetData(LobiRunHost, SteamBootstrap.LocalId.ToString());
            Toast(Outposters.Localization.Loc.Get("mp.migration_host"));
            Durum("loading.status.host_lost.label", Outposters.Localization.Loc.Get("loading.status.migration_self"));
            StartCoroutine(HostStartRoutine(devam: true, devamRunId: run));
        }

        /// <summary>(aşama 4) Göçlü oturumda kaydı olmayan kadro oyuncusu için KOPUK kayıt (yeni netId) — dönüş yolu bunu kullanır.
        /// Gövde/operatör lobi üye verisinden (Hello gelince gövde listesi tamamlanır); diğerlerine katılım + kopma duyurulur
        /// (kabuk dalga arasına kadar çekik kalır, dönüşte PlayerReconnected açar).</summary>
        int KadroYeniOyuncu(ulong steamId)
        {
            string op = "", govde = "";
            foreach (var m in _lobby.GetMembers())
                if (m.SteamId == steamId) { op = m.OperatorId ?? ""; govde = m.BodyName ?? ""; break; }
            byte id = _nextNetId++;
            var w = BeginWrite();
            w.Byte(id);
            w.ULong(steamId);
            w.ShortString(govde);
            w.ShortString(op);
            BroadcastEvent(NetMessageType.H2C_PlayerJoined, w);
            AddPlayer(new NetPlayerInfo { netId = id, steamId = steamId, isLocal = false, bodies = govde, operatorId = op, kopuk = true });
            PlayerDisconnected?.Invoke(_players[FindBySteamId(steamId)]);
            w = BeginWrite();
            w.Byte(id);
            BroadcastEvent(NetMessageType.H2C_PlayerDisconnected, w);
            _kadroYeniKayit.Add(steamId);
            OLog.Iz($"[NetSession] kadro oyuncusu icin kayit acildi (gocten sonra donus): netId={id}");
            return FindBySteamId(steamId);
        }

        /// <summary>(aşama 4) Göçte karakter seçimi koşudaki karakter olsun (menüde değişmiş olabilir): dönüş jetonundan.</summary>
        void JetondanKarakter(ulong run)
        {
            try
            {
                if (!System.IO.File.Exists(JetonYolu)) return;
                var j = JsonUtility.FromJson<DonusJetonu>(System.IO.File.ReadAllText(JetonYolu));
                if (j == null || j.runId != run) return;
                if (!string.IsNullOrEmpty(j.bodies)) SelectedCharacter.Bodies = j.bodies;
                if (!string.IsNullOrEmpty(j.operatorId)) SelectedCharacter.OperatorId = j.operatorId;
            }
            catch { }
        }

        // CLIENT: host'un koşu kontrol noktası (göçte yeni host bu kopyadan sürdürür)
        void OnKontrolNoktasiMsg(ulong sender, NetReader r)
        {
            if (Role != SessionRole.Client || sender != HostSteamId) return;
            var k = KosuKontrolNoktasi.Oku(r);
            if (k == null) return;
            if (_runId == 0 && RunAktif) _runId = k.runId;   // emniyet: kimlik başka yoldan gelmediyse host'unkini benimse
            if (k.runId == _runId) SonKontrolNoktasi = k;
        }

        /// <summary>HOST: kontrol noktasını herkese yay (Gameplay doldurur) + kendi kopyası.</summary>
        public void KontrolNoktasiYayinla(KosuKontrolNoktasi k)
        {
            if (!IsHost || k == null) return;
            k.runId = _runId;
            SonKontrolNoktasi = k;
            var w = BeginWrite();
            k.Yaz(w);
            BroadcastEvent(NetMessageType.H2C_KontrolNoktasi, w);
        }

        static void Toast(string msg)
        {
            var toast = FindFirstObjectByType<Outposters.Online.UI.ToastView>();
            if (toast != null) toast.Show(msg);
            else PendingAbortMessage = msg;
        }

        // ── DÖNÜŞ JETONU (disk) — oyun yeniden açılınca hangi lobiye/koşuya dönüleceği. Çökmeye dayanıklı yazım (geçici + taşı). ──
        [Serializable]
        sealed class DonusJetonu
        {
            public ulong lobbyId, runId, hostSteamId;
            public byte netId;
            public string bodies, operatorId;
            public long zamanUtcTicks;
        }

        static string JetonYolu => System.IO.Path.Combine(Application.persistentDataPath, "mp_donus.json");

        void DonusJetonuYaz()
        {
            if (_runId == 0 || _lobby == null || !_lobby.HasLobby) return;
            try
            {
                var j = new DonusJetonu
                {
                    lobbyId = _lobby.LobbyId, runId = _runId, hostSteamId = HostSteamId, netId = LocalNetId,
                    bodies = SelectedCharacter.Bodies, operatorId = SelectedCharacter.OperatorId,
                    zamanUtcTicks = DateTime.UtcNow.Ticks,
                };
                string tmp = JetonYolu + ".tmp";
                System.IO.File.WriteAllText(tmp, JsonUtility.ToJson(j));
                if (System.IO.File.Exists(JetonYolu)) System.IO.File.Delete(JetonYolu);
                System.IO.File.Move(tmp, JetonYolu);
                s_jeton = j; s_jetonOkundu = true;
            }
            catch (Exception e) { Debug.LogWarning("[NetSession] donus jetonu yazilamadi: " + e.Message); }
        }

        static void DonusJetonuSil()
        {
            s_jeton = null; s_jetonOkundu = true;
            try { if (System.IO.File.Exists(JetonYolu)) System.IO.File.Delete(JetonYolu); } catch { }
        }

        // (2026-10-16) Jeton önbelleği — ana menü düğmesi her yarım saniye soruyor; diski bir kez okur, yaz/sil günceller.
        static DonusJetonu s_jeton;
        static bool s_jetonOkundu;
        static DonusJetonu JetonOku()
        {
            if (s_jetonOkundu) return s_jeton;
            s_jetonOkundu = true;
            try { s_jeton = System.IO.File.Exists(JetonYolu) ? JsonUtility.FromJson<DonusJetonu>(System.IO.File.ReadAllText(JetonYolu)) : null; }
            catch { s_jeton = null; }
            return s_jeton;
        }

        const double JetonOmruDk = 45.0;
        static bool JetonBayat(DonusJetonu j) => (DateTime.UtcNow - new DateTime(j.zamanUtcTicks, DateTimeKind.Utc)).TotalMinutes > JetonOmruDk;

        // (2026-10-16) JETON TAZELEME — eskiden jeton yalnız BeginRun'da yazılıyordu: 45 dk'lık ömür koşunun BAŞINDAN sayılıyor, tam sürüm
        // koşusu 40-60 dk sürdüğünden geç dalgada kopan (oyunu yeniden açan) oyuncunun jetonu "bayat" sayılıp sessizce siliniyordu.
        // Koşu sürdükçe tazelenir → ömür "son bağlı an"dan sayılır.
        const float JetonTazelemeAraligi = 30f;
        float _jetonTazeleSonraki;
        void DonusJetonunuTazele()
        {
            if (!IsActive || !RunAktif || RunEndedLocal || _runId == 0) return;
            float simdi = Time.unscaledTime;
            if (simdi < _jetonTazeleSonraki) return;
            _jetonTazeleSonraki = simdi + JetonTazelemeAraligi;
            DonusJetonuYaz();
        }

        bool _sogukAcilisCalisiyor;   // SogukAcilisDonusu tek kopya (açılış + Steam geri geldi + kopma sonrası aynı anda tetiklenebilir)
        bool _jetonlaGiriliyor;       // JoinAsync uçuşta

        /// <summary>(2026-10-16) Ana menü "KOŞUYA DÖN" düğmesi görünsün mü: diskte taze (45 dk) dönüş jetonu var, oturumda değiliz,
        /// otomatik deneme de sürmüyor.</summary>
        public bool DonusMumkun
        {
            get
            {
                if (IsActive || SoloKosuda || _donusDeneniyor || _jetonlaGiriliyor || _lobby == null) return false;
                var j = JetonOku();
                return j != null && j.lobbyId != 0 && !JetonBayat(j);
            }
        }

        /// <summary>(2026-10-28 MP lobisi bunker'da) JETONLA dönüş sürüyor mu (KOŞUYA DÖN / soğuk açılış — yalnız koşuya dönmek için girilen
        /// lobi). Sürerken ana menü kalır — bunker lobisine geçilmez. DİKKAT: genel DonusDene (_donusDeneniyor) burada SAYILMAZ: HER lobi
        /// girişinde (davet kabulü dahil) ~1 sn "koşu var mı" diye bakar; sayılsaydı davetle girilen lobi menüde takılı kalırdı. Koşu sürüyorsa
        /// lobi "run" verisi zaten menüde tutar; veri geç gelirse bunker'dan da dönüş çalışır (sahneden bağımsız).</summary>
        public bool DonusSuruyor => _jetonlaGiriliyor || _sogukDonusRunId != 0;

        /// <summary>(2026-10-28) Lobi verisinde SÜREN bir koşu var mı ("run" dolu). Yalnız menü kararı içindir (lobi verisi gecikmeli gelir).</summary>
        public static bool LobideKosuVar(SteamLobbyService lobi) =>
            lobi != null && lobi.HasLobby && ulong.TryParse(lobi.GetData(LobiRun), out ulong run) && run != 0;

        /// <summary>
        /// (2026-10-28 MP lobisi bunker'da) Menüye dönüş / lobiye giriş anında hangi sahne açılsın: takım lobisindeysek ve lobide süren bir
        /// koşu yoksa (ya da bizim için koşu NORMAL bittiyse — host henüz RunEnd panelindeyken "run" verisi bayat durur) → BUNKER LOBİSİ;
        /// lobide koşu sürüyorsa (dönüş adayı) ya da dönüş denemesi sürüyorsa → eski ana menü + KOŞUYA DÖN. Lobi yok → ana menü.
        /// <paramref name="kosuSonu"/>: çağıran ÇOK OYUNCULU bir koşudan dönüyor mu (SceneLoader.ReturnToMainMenu, yüklü koşu solo DEĞİLSE) —
        /// yalnız o zaman <see cref="RunEndedLocal"/> sayılır. (inceleme 10-28) Bayrak SP koşu sonunda da true olur ve SP'de hiç sıfırlanmaz
        /// (SpKayitSistemi notu): SP koşudan dönüşte sayılsaydı "lobide koşu sürüyorsa ana menü + KOŞUYA DÖN" kuralı çiğnenirdi.
        /// </summary>
        public static bool BunkerLobisineGidilmeli(bool kosuSonu = false)
        {
            var b = SteamBootstrap.Instance;
            var lobi = b != null ? b.Lobby : null;
            if (lobi == null || !lobi.HasLobby) return false;
            var s = Instance;
            if (s != null && (s.IsActive || s.DonusSuruyor)) return false;
            if (kosuSonu && RunEndedLocal) return true;
            return !LobideKosuVar(lobi);
        }

        /// <summary>
        /// (inceleme 10-28) BUNKER EMNİYETİ — lobide "run" verisi dolu ama koşunun host'u ("runhost") artık lobi üyesi değil ve lobi sahibi
        /// BENİM (Role Offline, bunker'dayım): veri bayat olabilir (host RunEnd'deyken çöktü / oyunu kapattı → EndSession koşmadı). Normal yol
        /// OnLobbyMemberLeft'in ilk dalıdır (runhost ayrılınca DonusDene → kontrol noktası varsa göç, yoksa KosuVerisiniTemizle); bu çağrı o olay
        /// kaçtıysa (ör. ayrılma, koşu sahnesi boşalırken — SoloKosuda penceresinde — geldiyse) aynı kararı yeniden verdirir. Bunker kilidi
        /// (START/HAZIR "koşu sürüyor"da kapalı) yoksa sonsuza dek kalırdı. Ucuz değil (üye listesi) → çağıran seyreltir.
        /// </summary>
        public void BayatKosuVerisiniDenetle()
        {
            if (IsActive || SoloKosuda || _donusDeneniyor || DonusSuruyor || _lobby == null || !_lobby.HasLobby || !_lobby.IsLocalOwner) return;
            if (!LobideKosuVar(_lobby)) return;
            ulong runHost = ulong.TryParse(_lobby.GetData(LobiRunHost), out var rh) ? rh : 0;
            if (runHost != 0)
                foreach (var m in _lobby.GetMembers())
                    if (m.SteamId == runHost) return;   // koşunun host'u lobide → koşu (ya da onun RunEnd paneli) gerçekten sürüyor
            OLog.Iz($"[NetSession] bunker: kosu verisi var ama runhost ({runHost}) lobide degil — donus/temizlik karari yeniden veriliyor");
            StartCoroutine(DonusDene());
        }

        /// <summary>(2026-10-16) Ana menü "KOŞUYA DÖN": jetondaki lobiye (başka lobideysek ondan çıkıp) gir → DonusDene. Otomatik yollar
        /// (kopma anı / açılış / Steam geri geldi) bir şekilde kaçtıysa oyuncunun elindeki görünür yol.</summary>
        public void KosuyaDon()
        {
            if (!DonusMumkun) return;
            if (!SteamLobbyService.IsSteamOnline) { Toast(Outposters.Localization.Loc.Get("menu.steam_unavailable_hint")); return; }
            StartCoroutine(JetonlaDon(elle: true));
        }

        void OnSteamHazirDonus(bool hazir)
        {
            // (2026-10-16) Steam bağlantısı geri geldi (internet kopmuştu): lobisiz menüdeysek jetonla dönmeyi dene
            if (hazir && !IsActive && isActiveAndEnabled) StartCoroutine(SogukAcilisDonusu());
        }

        /// <summary>Oyun açılışı / kopma sonrası lobisiz menü / Steam geri geldi: geçerli (45 dk'dan taze) jeton varsa o lobiye katıl →
        /// LobbyEntered → DonusDene.</summary>
        IEnumerator SogukAcilisDonusu()
        {
            if (_sogukAcilisCalisiyor) yield break;
            _sogukAcilisCalisiyor = true;
            try
            {
                float t0 = Time.unscaledTime;
                while (Time.unscaledTime - t0 < 60f && (!SteamBootstrap.IsReady || SceneLoader.Instance == null || SceneLoader.Instance.IsLoading))
                    yield return null;
                yield return new WaitForSecondsRealtime(2f);
                while (true)
                {
                    // (2026-10-16) Steam açık ama ÇEVRİMDIŞI (internet yok): JoinAsync başarısız olur ve jeton "lobi yok" sanılıp silinirdi →
                    // jeton tazeyken çevrimiçi olmayı bekle (kopan host/oyuncu bağlantı gelince kendiliğinden döner)
                    while (!SteamLobbyService.IsSteamOnline && !IsActive && !SoloKosuda)
                    {
                        var j0 = JetonOku();
                        if (j0 == null || j0.lobbyId == 0 || JetonBayat(j0)) yield break;
                        yield return new WaitForSecondsRealtime(2f);
                    }
                    if (!SteamBootstrap.IsReady || IsActive || _lobby == null || _lobby.HasLobby) yield break;   // oyuncunun kendi lobisini bozma
                    yield return JetonlaDon(elle: false);
                    // girildi / jeton silindi (koşu yok) → bitti; bağlantı katılım sırasında yine gittiyse (jeton duruyor, lobisiz) yeniden bekle
                    var j1 = JetonOku();
                    if (IsActive || SoloKosuda || _lobby.HasLobby || j1 == null || JetonBayat(j1)) yield break;
                    yield return new WaitForSecondsRealtime(5f);
                }
            }
            finally { _sogukAcilisCalisiyor = false; }
        }

        IEnumerator JetonlaDon(bool elle)
        {
            if (_jetonlaGiriliyor || IsActive || SoloKosuda || _lobby == null) yield break;
            var j = JetonOku();
            if (j == null || j.lobbyId == 0) yield break;
            if (JetonBayat(j)) { DonusJetonuSil(); if (elle) Toast(Outposters.Localization.Loc.Get("mp.rejoin_refused")); yield break; }
            if (_lobby.HasLobby && _lobby.LobbyId == j.lobbyId)
            {
                // zaten o lobideyiz (P2P koptu, lobi kaldı): koşu hâlâ sürüyorsa doğrudan iste; bittiyse jeton bayat — takım lobisinden ÇIKMA
                if (ulong.TryParse(_lobby.GetData(LobiRun), out var lobiKosusu) && lobiKosusu == j.runId) StartCoroutine(DonusDene());
                else { DonusJetonuSil(); Toast(Outposters.Localization.Loc.Get("mp.rejoin_refused")); }
                yield break;
            }
            _sogukDonusRunId = j.runId;   // yalnız dönmek için girilen lobi: koşu yoksa DonusDene lobiden çıkar
            OLog.Iz($"[NetSession] onceki kosu jetonu: lobiye geri katiliniyor ({j.lobbyId}, {(elle ? "elle" : "otomatik")})");
            Toast(Outposters.Localization.Loc.Get("mp.rejoin_trying"));
            _jetonlaGiriliyor = true;
            var gorev = _lobby.JoinAsync(j.lobbyId);   // başka lobideysek JoinAsync önce ondan çıkar (yalnız elle yolda olur)
            while (!gorev.IsCompleted) yield return null;
            _jetonlaGiriliyor = false;
            if ((gorev.IsFaulted || !gorev.Result) && !SteamLobbyService.IsSteamOnline)   // bağlantı yine gitti — jeton bayat DEĞİL, sonra dene
            {
                _sogukDonusRunId = 0;
                Toast(Outposters.Localization.Loc.Get("menu.steam_unavailable_hint"));
            }
            else if (gorev.IsFaulted || !gorev.Result)   // lobi yok — host oyunu kapattı / koşu bitti: jeton bayat
            {
                OLog.Iz("[NetSession] jetondaki lobiye girilemedi — jeton siliniyor");
                DonusJetonuSil(); _sogukDonusRunId = 0;
                Toast(Outposters.Localization.Loc.Get("mp.rejoin_refused"));
            }
        }

        // ------------------------------------------------------------------ iç yardımcılar

        int FindBySteamId(ulong steamId)
        {
            for (int i = 0; i < _players.Count; i++)
                if (_players[i].steamId == steamId) return i;
            return -1;
        }

        void AddPlayer(NetPlayerInfo p)
        {
            if (FindBySteamId(p.steamId) >= 0) return;
            _players.Add(p);
            PlayerJoined?.Invoke(p);
            OLog.Iz($"[NetSession] oyuncu katildi: netId={p.netId} steam={p.steamId} local={(p.isLocal ? 1 : 0)} (toplam {_players.Count})");
        }

        void RemovePlayerAt(int idx)
        {
            var p = _players[idx];
            _players.RemoveAt(idx);
            PlayerLeft?.Invoke(p);
            OLog.Iz($"[NetSession] oyuncu ayrildi: netId={p.netId} (kalan {_players.Count})");
        }
    }
}
