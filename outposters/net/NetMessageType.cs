namespace Outposters.Online.Net
{
    /// <summary>
    /// W2a — mesaj tipleri (paketin İLK byte'ı). CLAUDE.md: aralıklı, C2H/H2C yön etiketli.
    /// Aralıklar: 1-19 oturum · 20-39 oyuncu durumu · 40-59 combat · 60-79 run/wave/ekonomi ·
    /// 80-99 yakın dövüş · 102 tüketim (NetItemBridge) · 103-129 boss dövüşleri (103-109 Matriark · 110-117 Mrs. Fabulous ·
    /// 118-123 Crossing Guard · 124-129 Doorman) · 130-134 yetenek otorite/relay (2026-10-05) · 135-141 upgrade senkronu (2026-10-06) · 142-145 mermi sistemi · 146-147 laptop/kart temposu (2026-10-06) · 148-151 zombi kimliği/şampiyon (Paket 2) · 152-155 kalıntı/Leşçi (Paket 4) ·
    /// 156 zombi hamlesi (Paket 5, v22) · 170-177 atılabilirler (2026-10-18; 170-179 ayrıldı) · 200+ snapshot.
    /// Sıradaki boş id: 162 (2026-10-11 Evrim — 159/160 müttefik etkisi, 161 dünya objesi hareketi v25'te verildi; run/ekonomi aralığında
    /// 76-79 boş, 72 = H2C_BasePower, 73 = H2C_EvrimTeklifi, 74 = H2C_PoiSwitchUsed (2026-10-12), 75 = H2C_DalgaCephesi (2026-10-15, v28)).
    /// (151 / 154 / 155 rezerv — kullanılmıyor, verme.) Oturum aralığında 16-19 boş (10 = PlayerDisconnected, 11-15 yeniden bağlanma).
    /// YENİ mesaj eklerken doğru aralığa koy, mevcut numaraları DEĞİŞTİRME (sürüm uyumu).
    /// </summary>
    public enum NetMessageType : byte
    {
        None = 0,

        // ---- oturum / el sıkışma (1-19) — reliable ----
        H2C_StartGame = 1,     // host → herkes: sahneyi yükle (sceneKey string)
        C2H_Hello = 2,         // client → host: sahne yüklendi, hazırım
        C2H_VersionReject = 9, // client → host: protokol sürümüm uymadı (payload: client'ın sürümü) — host 30s
                               //   barrier'ı beklemeden START'ı NEDENLİ iptal eder. v6 host bu tipi tanımaz →
                               //   dispatcher sessizce yutar (o kuyruk kapatılamaz, dokümante taviz).
        H2C_Welcome = 3,       // host → client: senin netId'in + mevcut oyuncu listesi
        H2C_PlayerJoined = 4,  // host → herkes: yeni oyuncu (netId, steamId)
        H2C_PlayerLeft = 5,    // host → herkes: oyuncu ayrıldı (netId)
        H2C_EndSession = 6,    // host → herkes: oturum bitti (menüye dön)
        H2C_BeginRun = 7,      // host → herkes: HERKESİN sahnesi yüklendi → run başlasın (barrier açılır, loading kapanır)
                               //   yük: runId ULong (2026-10-09) · zorluk Byte (2026-10-11 Zorluk, v25 — koşu kademesi 0..4; dönen oyuncuya da;
                               //   aynı bayt H2C_KontrolNoktasi 158'in SON baytı — göçte yeni host oradan sürdürür)
        H2C_AbortStart = 8,    // host → herkes: biri zamanında yükleyemedi → START İPTAL, lobiye dön (payload: suçlu steamId)
        H2C_PlayerDisconnected = 10, // (2026-10-09, v23) host → bağlı herkes: RUN ORTASINDA oyuncunun bağlantısı koptu (netId Byte).
                                     //   PlayerLeft DEĞİL: kayıt ve upgrade'leri KORUNUR, kabuğu dünyadan çekilir (yeri koşu sonuna dek
                                     //   ayrılmış — yeniden bağlanma aşaması bu yuvaya geri sokar). Run öncesi ayrılma hâlâ PlayerLeft (5).
        // ---- (2026-10-09, v24) YENİDEN BAĞLANMA — koşudan kopan oyuncu aynı koşuya aynı netId ile döner (dalga arasında içeri alınır) ----
        H2C_PlayerReconnected = 11, // host → bağlı diğerleri: kopuk oyuncu geri döndü (netId Byte) — kabuğu dünyaya geri açılır
        C2H_RejoinRequest = 12,     // dönen client (Role=Offline, lobi üyesi) → lobi sahibi: ProtocolVersion UShort · runId ULong
        H2C_JoinInProgress = 13,    // host → dönen: ProtocolVersion UShort · sceneKey ShortString · runId ULong → sahneyi yükle + Hello
        H2C_RejoinWait = 14,        // host → bariyerde bekleyen dönen (3 sn'de bir nabız): durum Byte (0 = dalga sürüyor, arasını bekle)
        H2C_RejoinRefused = 15,     // host → dönen: neden Byte (1 koşu yok/bitti · 2 sürüm · 3 kadroda yok)

        // ---- oyuncu durumu (20-39) ----
        PlayerState = 20,      // iki yönlü, unreliable: client kendi durumunu host'a; host TÜM oyuncuları herkese (demo: client-auth hareket).
                               // v9 payload 16B: netId(1) + pos half3(6) + gövdeYaw half(2) + hız(1) + hp(1) +
                               //   bayraklar(1: bit0 havada, bit1 downed, bit2 sprint, bit3 çift el) + sağSilah(1) +
                               //   aimPitch(1) + solSilah(1) + aimYaw(1). SON BYTE v9'da EKLENDİ: bakış yaw'ının
                               //   GÖVDE yaw'ına göre farkı (0..255 ↔ -180..+180°) — kabuğun yatay nişanı bundan gelir.
                               // v11 (2026-09-24): bayrak bit4 = KNOCKDOWN aktif (boss ezmesi) → kabuk devrilme klibini
                               //   0→1 kenarında oynatır, 1→0'da kalkar. Boyut aynı, ANLAM değişti (v9 emsali).
        H2C_PlayerDamaged = 21, // reliable: host'ta zombi bir oyuncu kabuğunu vurdu → sahibi client kendi Health'ine uygular
                                // v11 (2026-09-24): payload SONUNA armorPen Byte (0..255 ↔ 0..1, DamageInfo.armorPen —
                                //   boss mermisinin düz zırh delmesi sahibin zırh hesabına taşınsın). Yazıcı/okuyucu BİRLİKTE.
                                // v22 (Paket 5): düzen aynı; tür baytında DamageKind.Bleed = 8 (zombi kanama DoT'u —
                                //   host tikler, sahibinde kanama ikonu türden türetilir; ayrı mesaj YOK).
        Ping = 22,             // iki yönlü, reliable: oyuncu dünyaya işaret koydu (netId + pos) — host netId'yi sender'dan çözüp relay eder
        PingRemove = 23,       // iki yönlü, reliable: bir ping silindi (payload: SAHİBİNİN netId'si) — herkes silebilir, host doğrulayıp relay eder
        H2C_PlayerKnockback = 24, // reliable: host'ta zombi (Brute vb.) bir oyuncu KABUĞUNU itti → sahibi kendi TPS knockback'ini uygular
                                  // (kabuk render kuklası: CC'si bilinçli KAPALI — host kabuğa fizik uygulayamaz, sahibine iletir)
        H2C_PlayerSlow = 25,      // (2026-08-21) reliable: host'ta bir oyuncu KABUĞU yavaşlatıldı (asit tükürüğü /
                                  // boss frost slam) → sahibi kendi PlayerTPSController.ApplySlow'unu uygular.
                                  // H2C_PlayerKnockback deseninin birebiri: kabukta TPSController sanitize edilmiş
                                  // (yok), slow SESSİZCE düşüyordu — durum fiziği gibi slow da SAHİBİNDE işlenir.

        // ---- combat (40-59) — reliable ----
        C2H_FirePressed = 40,  // client ateş etti (kozmetik yayın için; hasar HitClaim'de). v9 payload 20B:
                               //   netId(1) + namlu half3(6) + yön half3(6) + endPoint half3(6) + silah/el(1).
                               //   Son byte v9'da BİT ALANI: bit7 = atış eli (0 sağ / 1 sol), bit0-6 = loadout
                               //   index'i (127 = bilinmiyor). Boyut aynı, ANLAM değişti → ProtocolVersion 9.
        C2H_HitClaim = 41,     // client "vurdum" iddiası (netId + bölge) → HASAR HESABI HOST'TA (kırmızı çizgi)
                               // v22 (Paket 5): eski `explosive` Bool baytı → BAYRAK baytı: bit0 patlayıcı · bit1-4 DamageKind
                               //   (4 bit, Bleed=8 sığar) · bit5 parça (+pieceIdx Byte = ZD ekipman yuva index'i) · bit6 patlama
                               //   merkezi (+merkez PositionHalf + yarıçap Byte ×0.1 m) · bit7 zırh delme (+pen Byte 0..255 ↔ 0..1;
                               //   YALNIZ bit5 ile — parça emmesi × (1 − pen), D8). Ekler BİT SIRASIYLA: [bit5] pieceIdx · [bit6] merkez +
                               //   yarıçap · [bit7] pen. Bitler birbirini dışlamaz (roket doğrudan kaska: bit5 + bit6) → boyut
                               //   15 / 16 (parça) / 17 (parça + delme) / 22 (merkez) / 23 (parça + merkez) / 24 (üçü) B.
                               //   Host: bağışıklık filtresinden SONRA kind → DamageInfo; parçada index + takılı + nokta mesafesi
                               //   denetimi ve host AbsorbHit(kind, pen); patlamada merkez + yarıçap kırpılır → BlastPieces. Client ASLA
                               //   AbsorbHit / DetachAll / BlastPieces çalıştırmaz. Yazıcı/okuyucu BİRLİKTE (NetZombieBridge).
        H2C_HitConfirm = 42,   // host onayı → hit marker/damage number
        H2C_EnemyDied = 43,    // host: zombi öldü (pozisyon) → client kill feed/gold/telemetry
        H2C_ZombieDied = 44,   // host: ölen zombi listesi [tick + count + (netId + ölümBayrağı)] → client kabukta ölüm
                               // (2026-09-04) tick BAŞLIĞI eklendi + her host karesinde gönderilir (snapshot'ı beklemez):
                               // animasyonu oynatır. (2026-08-21) ölümBayrağı EKLENDİ: bit0 = FaceUp (patlayıcı/
                               // headshot ölümü — host ZombieCombat.OnDied'ın seçtiği poz), bit1 = explosive
                               // (client ragdoll'u aynı blast pop'uyla itilir). Eski client id%2 UYDURUYORDU.
                               // ⚠ Yazıcı/okuyucu BİRLİKTE değişir — stale-sweep yolu varsayılan 0 yazar.
        C2H_AbilityUsed = 45,  // client yetenek cast etti (KOZMETİK yayın — etki cast edenin makinesinde; NetAbilityBridge)
        H2C_AbilityUsed = 46,  // host relay: (netId + abilityId + rol/tier + origin) → kabukta cast VFX'i
                               // (2026-10-05) v16'da payload genişler — 3A (45/46: + point PositionHalf + targetId UShort, 0 = yok).
        C2H_ReviveRequest = 47, // client E-hold ile downed kabuğu kaldırdı → host doğrular (kabuk downed mı)
        H2C_Revived = 48,       // host: (netId) dirildi → sahibi kendi Health'ine %HP basar, diğerleri kabuk durumunu düzeltir
        H2C_FireCosmetic = 49,  // host relay: v9 payload 20B (netId + namlu + yön + endPoint + silah/el biti — C2H=40 ile
                                // BİREBİR aynı düzen) → kabukta flash/kovan/ses/anim/roket kopyası (UNRELIABLE — NetFireBridge).
                                // v9: YÖN artık kabuğun namlusuyla EZİLMEZ — ağdaki yön atanın gerçek nişanıdır.
        H2C_PlayerGrabbed = 50, // host: crawler biter (netId) oyuncusunu yere sabitledi/bıraktı → sahibi kendi SetGrabbed'ini uygular
        C2H_AbilityMark = 51,   // client cast: zombiye mark kondu/kalktı (zombieNetId + abilityId + marked + duration) → host doğrular
        H2C_AbilityMark = 52,   // host relay: mark durumu → her client kendi kabuğunda mark VFX'ini oynatır (+host otoriter mult uygular)
                                // (2026-10-05) v16'da payload genişler — 3A (51/52: + flags Byte, bit0 ignoreArmor).
        C2H_AbilityArea = 53,   // client cast: alan efekti (toxic cloud/antidote) kondu (abilityId + pos + radius + duration)
        H2C_AbilityArea = 54,   // host relay: alan efekti → her client lokal pooled alan VFX'ini oynatır
                                // (2026-10-05) v16'da payload genişler — 3A (53/54: + zoneSeq UShort + power UShort(half)).
        H2C_ZombieLeapStart = 55, // host: leaper sıçrama telegraf başladı (netId + hedef pos) → client gösterge + klipler + parabol
        H2C_ZombieLeapLand = 56,  // host: leaper indi (netId + pos) → client iniş klibi + nuke ExplosionEvent (lokal, pooled)
        H2C_ZombieSpit = 57,      // host: menzilli zombi tükürük attı (netId + from + vel) → client GÖRSEL mermi (hasarsız)
        H2C_Explosion = 58,       // host: kozmetik patlama (bomber vb.) (netId + pos) → client shell data'sından ExplosionEvent
        H2C_ZombieAttack = 59,    // host: zombi SAVURDU (batch: count + [netId + attackType + attackVariant]) → kabukta
                                  // AYNI saldırı klibi + saldırı sesi. DİSKRET olay → reliable (snapshot'ta taşınmaz:
                                  // round-robin pencere kaçırırsa savurma HİÇ görünmezdi). Hasar YOK — otorite host'ta.
                                  // v22 (Paket 5): düzen aynı; ZombieAttackType 5 WeaponOneHand · 6 WeaponTwoHand · 7 Combo ·
                                  //   8 Vomit · 9 Throw. Kombo adımları da buradan (varyant = adım). Şarj enum'da YOK (156).
        // v10 NOT: ateş mesajları (40/49) artık ANİMASYON OYNATMAZ ve SİLAH KUŞANDIRMAZ — ikisi de saldırı
        // başlangıcı kanalına (80/81) taşındı. 40/49'da kalan iş yalnız mermi görselleri: flash, tracer,
        // roket kozmetiği. Payload v10'da 21B: netId(1) + pos(6) + yön(6) + endPoint(6) + silah(1, katalog
        // index'i) + el(1). v9'daki "bit7 = el" paketlemesi kaldırıldı (katalog 255'e kadar çıkabiliyor).

        // ---- SALDIRI BAŞLANGICI (80-99) — reliable ----
        // v10 (2026-09-04) ROL DEĞİŞTİ: bu çift artık YALNIZ melee savurmasını değil, HER TÜRLÜ saldırının
        // BAŞLADIĞI ANI taşır (melee + ateşli). Gerekçe: saldırılar animation event tabanlı olduğu için
        // "atış anı" klibin ortasında gelir; onu göndermek uzak oyuncunun animasyonunu yarım klip geciktirir.
        // Kabuk animasyonu bu mesajla başlar, klip süresi de payload'daki süreye sığdırılır.
        // Adlar tarihsel (enum değeri = ağ sözleşmesi, değiştirilmiyor). Hasar bu yoldan GEÇMEZ: host-otoriter.
        C2H_MeleeSwing = 80,   // client saldırıya başladı → host doğrular + relay. v10 payload 5B:
                               //   netId(1) + flags(1: bit0 sol el, bit1 melee) + sağ silah(1) + sol silah(1)
                               //   + süre(1, sn×50). Silah kimliği = NetWeaponCatalog index'i (255 = boş el).
                               //   v18: 6B — + animRate(1, ×100; 0 = bilinmiyor) (2026-10-06 mermi sistemi; kabukta saldırı hızı, M16).
        H2C_MeleeSwing = 81,   // host relay: C2H=80 ile BİREBİR aynı 5B düzen → kabukta AYNI silah, AYNI el, AYNI tempo
                               //   (süre ağdan; klip uzunluğunu kabuk kendi silah profilinden çözer).
                               //   v18: 6B — + animRate(1, ×100; 0 = bilinmiyor) (2026-10-06 mermi sistemi).

        // ---- dünya eşyaları (loot) — reliable. Dağılım seed'den DETERMİNİSTİK (herkes aynı eşyayı aynı yerde
        // görür); alma/bırakma relay edilir. Drop id'lerini HOST tahsis eder (çakışma olmaz).
        C2H_ItemSeedReq = 82,  // client sahnesi hazır → seed'i istiyor (kayıp mesaj riski yok: isteyen sorar)
        H2C_ItemSeed = 83,     // host: loot seed'i (int)
        C2H_ItemTaken = 84,    // client bir eşyayı aldı (id) → host kaldırır + relay
        H2C_ItemTaken = 85,    // host relay: (id) → herkes eşyayı kaldırır
        C2H_ItemDrop = 86,     // client silah bıraktı (loadout idx + pos + vel) → host id verip yayınlar
        H2C_ItemDrop = 87,     // host: (id + loadout idx + pos + vel) → herkes (bırakan dahil) drop'u spawn eder
                               // (2026-10-07 Paket 5 W2-L, düzen/boyut AYNI) kind 1/2 (yerleşim): vel.x = kalan ömür (sn, half; 0 = marker loot'u,
                               // > 0 = düşüş loot'u — zombi medkit'i / K12 silahı; client yalnız yanıp söndürür, kaldırma host'un 85'iyle)

        // ---- düşman efekt düşürmeleri (2026-08-15) — reliable. Zar HOST'ta atılır (client relay edilen
        // kill event'inde ZAR ATMAZ — herkes aynı drop'u aynı yerde görür); alma = client talep + host hakemliği.
        H2C_EffectDrop = 88,   // host: ölen düşmandan efekt pickup'ı düştü (id + kind + pos)
        C2H_EffectTaken = 89,  // client: üstünden geçtim, talep (id) → host doğrular (süresi geçen/kapılan düşer)
        H2C_EffectTaken = 90,  // host: (id + kind + kazanan steamId) → herkes kaldırır; kazanan etkiyi lokal uygular
        C2H_LaptopClaim = 91,  // client: laptopta E-hold bitti (upgradeId) → host sırayı doğrular, cevap H2C_UpgradeUnlocked

        // ---- zombi kozmetik ipuçları (2026-08-20) — reliable. "herkeste aynı görüntü/ses" denetiminin çıktısı.
        // Combat aralığı (40-59) DOLU olduğu için burada; 80-99 zaten alt-bloklara bölünmüş bir taşma alanı.
        // SALT GÖRSEL/İŞİTSEL: hasar, otorite ve hedefleme bu yoldan GEÇMEZ.
        H2C_ZombieCue = 92,    // host: batch [count + (netId + cue + a + b)] → kabukta kısa ipucu:
                               //   cue0 = telegraph (a = TelegraphKind, b = süre×50 → 20 ms adım)
                               //   cue1 = hit-react (a = ZombieHitReaction, b = varyant index'i)
                               // DİSKRET olay → reliable event (H2C_ZombieAttack ile birebir aynı gerekçe:
                               // snapshot round-robin penceresi kaçırırsa UYARI HİÇ GÖRÜNMEZ = kalıcı kayıp).
                               // v22 (Paket 5): cue 9 = LeapIptal (TANIMLI, kullanılmaz — Leaper'a dokunulmadı) ·
                               //   cue 10 = KomboKesildi (itme/ağır vuruş/sersemleme kalan kombo adımlarını kesti).
                               //   cue0 TelegraphKind yeni değerleri: 12 Cone · 13 Throw · 14 Combo · 15 Emerge.
        H2C_ZombieFx = 93,     // (2026-08-21) host: batch [count + (netId + fxKind + fxKind'e göre pos YA DA
                               // süre byte'ı)] → kabukta ALAN/ANLIK zombi VFX'i: aura çığlık halkası, alıcı
                               // buff pulse'ı, summon flash'ı, burrower emerge patlaması, boss slam/leap.
                               // Kaynak bileşenler client'ta DisableOnClient'ta → bu görseller kabukta ancak
                               // relay ile var olur. Prefab AĞDA TAŞINMAZ: client kabuğun ZD data'sından çözer
                               // (H2C_Explosion ilkesi). SALT GÖRSEL — hasar/durum/otorite geçmez (burrower
                               // underground DURUMU ayrı iş: snapshot bit6, mp-durum grubu).
                               // v22 (Paket 5): kind 7 = DestekBagi (+ hedef netId UShort + bağ Byte: bit0-6 süre ×0.02 s
                               //   (≤ 2,54 sn), bit7 tür 0 iyileştirme / 1 hız — NetZombieBridge.FxCarriesHedef / BagBaytPaketle) ·
                               //   8 = KoniPuskurtme (pos) · 9 = SarjCarpma (pos).
        H2C_ZombieHop = 94,    // (2026-08-21) host: zombi PARABOL zıplayışı başlattı (düşüş linki / zorunlu
                               // iniş / tırmanma — ZombieAgent.SetupLinkJump). Payload: netId + to(half3) +
                               // dur(×50 byte) + hop(half) + flags[bit0 upward, bit1 forced]. from TAŞINMAZ:
                               // kabuğun o anki pozu zaten snapshot'la senkron. DİSKRET olay → reliable
                               // (round-robin pencere kaçırırsa yay HİÇ oynamaz, kabuk düz süzülürdü).
        H2C_ArmorBreak = 95,   // (2026-08-21) host: zombi zırh PARÇASI koptu (netId + parça index'i) → client
                               // AYNI index'teki ArmorPiece'i kırar (ZombieArmor._pieces sırası deterministik:
                               // GetComponentsInChildren aynı prefab'ta her makinede aynı sırayı verir).
                               // NADİR olay → tekil reliable event (batch gereksiz). Hasar/otorite TAŞIMAZ —
                               // kırılma kararı host'ta (host'un kendi atışları + blast DetachAll).
                               // v22 (Paket 5) düzen: netId UShort · idx Byte (ZD EKİPMAN YUVA index'i) · bayrak Byte
                               //   (bit0 yağma/loot oldu · bit1 ölüm düşüşü · bit2 patlama · bit3 sessiz). Client önce kimlik
                               //   önbelleğinin `kirik` maskesine yazar (kabuk yoksa da), kabuk varsa uygular. SAF ölüm düşüşü
                               //   (bit1, bit0'sız) relay EDİLMEZ — client 44'te KillShellFeedback → ZombieArmor.OlumBasladi ile lokal üretir.
        H2C_BulletImpact = 96, // (2026-08-21) İKİ YÖNLÜ (Ping deseni), UNRELIABLE (State kanalı): bir oyuncunun
                               // mermi İSABETİ (netId + point + normal + flags[bit0 hitEnemy, bit1 headshot] +
                               // surface) → diğer makineler BulletImpactEvent'i remote=true ile yeniden yayınlar
                               // (kan sıçraması / yüzey kıvılcımı / decal / isabet sesi). H2C_FireCosmetic'e
                               // EKLENEMEZDİ: WeaponFiredEvent raycast'ten ÖNCE yayınlanıyor — isabet o anda
                               // bilinmiyor. HASAR BU YOLDAN GEÇMEZ; kayıp paket dert değil (kozmetik).
        C2H_ArmorBreakFlat = 97, // (2026-08-24) client: zırhlıya headshot → DATA-zırh (FlatReduction) kırıldı
                               // (netId + point half3). Host otoriter kopyada BreakFlatArmor uygular (kendi
                               // atışları artık tam hasar — parite) + H2C_ArmorBreakFlat ile herkese yayar.
                               // NADİR olay → tekil reliable (H2C_ArmorBreak=95 gerekçesi). Normal TAŞINMAZ:
                               // alıcı "lokal oyuncudan dışa" yaklaşıklar (OnArmorBreakMsg taviziyle aynı).
        H2C_ArmorBreakFlat = 98, // (2026-08-24) host: zombinin DATA-zırhı kırıldı (netId + point half3) →
                               // client kabukta BreakFlatArmorRemote (FlatReduction=0 + kıvılcım/skull VFX +
                               // rozet; idempotent — atıcı client lokal kırmışsa no-op). Yazıcı/okuyucu
                               // BİRLİKTE değişir. HASAR BU YOLDAN GEÇMEZ (kırılma kararı atıcı+host'ta).
        AbilityBlast = 99,     // (2026-08-26) İKİ YÖNLÜ (Ping deseni), reliable: yetenek PATLAMASI oldu
                               // (mayın/yem/yıkım şarjı/basınç/infaz — BlastCore). Payload: abilityId
                               // ShortString + pos half3 + radius half. Prefab AĞDA TAŞINMAZ: alıcı
                               // OperatorCatalog'dan abilityId→asset çözer (H2C_Explosion ilkesi) ve lokal
                               // ExplosionEvent + AbilityBlastEvent(remote=true) yayınlar (ses binder'dan).
                               // SALT GÖRSEL/SES — hasar/devirme otoritesi bu yoldan GEÇMEZ.
        AbilityWorldMark = 100, // (2026-08-26) H2C reliable: HOST'ta yaşayan yetenek dünya-objesi (mayın/yem)
                               // GÖRSEL işareti. Payload: kind byte (0=mayın,1=yem) + op byte (0=yerleştir,
                               // 1=kaldır) + seq ushort (host sayacı — hangi gövde) + pos half3 (+ kind=0'da
                               // triggerRadius half). Client'ta collider'sız/scan'siz REMOTE gövde havuzunu
                               // sürer (AbilityWorldSystems.ApplyRemoteMark). Otorite/hasar TAŞIMAZ.
                               // (2026-10-05) v16'da payload genişler — 3A (op 2 = FIFO, 3 = ömür + SONA ownerNetId
                               // Byte, 255 = bilinmiyor).
                               // (2026-10-11 Evrim, v25) op 4 = ZOMBİYE YAPIŞTI (Vera Q-A Yapışkan Mayın): ownerNetId'den SONRA
                               // zombieNetId UShort — alıcı uzak gövdeyi o zombi kabuğuna bağlar (takip; zombi ölür/kaybolursa
                               // son konumda kalır). Patlama/kaldırma yine op 1/2/3. Hareket akışı için bkz. 161.
        C2H_AbilityWorldPlace = 101, // (2026-08-26) client reliable: mayın/yem/yıkım hattı CAST İSTEĞİ —
                               // dünya objeleri artık YALNIZ host'ta yaşar (host-authoritative). Payload:
                               // abilityId ShortString + pos half3 (+ DemolitionLine'da dir half3; uzunluk
                               // asset'ten — client'a güvenilmez). Host doğrular (rate clamp + kabuğa ≤40m)
                               // ve kendi AbilityWorldSystems'ında ownerId=gönderen ile koşar (kill aidiyeti).
                               // (2026-10-05) v16'da payload genişler — 3A (+ power UShort(half) + area UShort(half)).
        ConsumableUse = 102,   // (2026-09-24 BELGE) 2026-09-01'den beri CANLI: NetItemBridge bunu enum üyesi olmadan
                               // `(NetMessageType)102` ham cast'iyle kullanıyor (medkit tüketim isteği + host onayı,
                               // iki yönlü). Enum'a YALNIZ numara çakışmasın diye yazıldı — NetItemBridge'e dokunulmadı,
                               // ağda değişiklik yok. Dispatcher tip başına TEK handler tutar (Register üstüne yazar):
                               // 102'yi başka bir köprüye verme.

        // ---- MATRİARK boss dövüşü (103-108, 2026-09-24) — tek boss → netId TAŞINMAZ. NetBossBridge (GameSession kökü).
        // Host sim ağ bilmez: BossFightBase statik olaylarını yayınlar, köprü bunları çevirir. Client'ta boss "kabuk"
        // (BossFightBase.Kabuk*) — AI/hasar/ezme YOK, yalnız poz + can + faz + nişan + atış çizimi.
        // Pozisyon TEK VARLIK istisnası olarak Vector3Full: PositionHalf'in ±6 cm titremesi 15 Hz'de ±1-2 m/sn sahte hız
        // üretir → ScooterYatma'nın yaw-hızı türevi, motor pitch'i ve teker dönüşü titrerdi. Kozmetik uçlar PositionHalf.
        H2C_BossPhase = 103,   // host reliable: dövüş fazı geçişi. Payload: faz(1) → 0 = kapat (Durdur: run bitti / dövüş
                               //   koptu — client sinematiği iptal + kabuk tam restore), 4 = geliş sinematiği: n(1) +
                               //   n × [netId(1) + ışınlanma pos Vector3Full(12)] (host netId ARTAN sırayla hesaplar; her
                               //   client YALNIZ kendi slotuyla kendini ışınlar — sahip-otoriter hareket), 5 = dövüş başladı:
                               //   maxHp Float(4, co-op ölçekli, host'ta kilitli) + pos Vector3Full(12) + yaw Float(4).
        H2C_BossState = 104,   // host UNRELIABLE (State kanalı), 15 Hz, 25B: seq UShort + simPos Vector3Full + simYaw Float
                               //   + hp Float (MUTLAK) + bayrak(1: bit0-1 faz no, bit2 ezme uyarısı (korna+far), bit3 son
                               //   0.3 sn'de vuruldu, bit4 ölü/ölüyor) + sağ el hedefi(1) + sol el hedefi(1)
                               //   (0..253 = oyuncu netId, 254 = üs, 255 = hedef yok). Pos/yaw SAF SİM — transform DEĞİL
                               //   (ScooterYatma aynı transform'a roll + kaldırma yazar; client kendi yatmasını ekler).
                               //   Sürekli durum unreliable: kayıp paket kendini onarır. GEÇ KATILIM KAPSANMAZ — kabuk
                               //   yalnız 103/faz5 (maxHp) ile kurulur; run ortası katılım zaten kapalı (SetSessionJoinable).
        H2C_BossFire = 105,    // host reliable: boss bir el silahıyla ateş etti. Payload 13B: sağ el mi(1) + namlu half3(6) +
                               //   iz bitişi half3(6). Client BossAtes.UzakAtisCiz ile ÇİZER (flash/iz/ses/geri tepme) —
                               //   HASAR YOK. Reliable: boss'ta "görünen mermi = hasar" ilkesi; iz kaybolup hasar gelirse
                               //   oyuncu görünmeyen mermi yer (~8 atış/sn × 14B, reliable kanal için sorun değil).
        C2H_BossHitClaim = 106, // client reliable: boss kabuğunu vurdum. Payload 13B: hasar Float + headshot Bool + nokta
                               //   half3 + explosive Bool + element Byte (C2H_HitClaim=41 düzeninin id'siz hali). Host
                               //   doğrular (oturumda mı, dövüş akıyor mu, boss canlı mı, 0 < hasar (400'e KIRPILIR — HitClaim ile aynı), nokta sim
                               //   pozuna ≤ 8 m) ve attackerId = GÖNDEREN ile uygular (kill aidiyeti). HASAR HOST'TA.
        H2C_BossDied = 107,    // host reliable: boss öldü. Payload: killerId ULong (bilgi — kill-feed/telemetri kaydı
                               //   H2C_EnemyDied=43 ile ZATEN gidiyor; client ikinci kez YAYINLAMAZ). Client kabuğu ölüm
                               //   gösterisine geçer; bu mesajdan SONRA gelen H2C_BossState'ler kabuğa uygulanmaz.
        H2C_PlayerKnockdown = 108, // host reliable, TEK HEDEF (SendEventTo sahibine): boss bir oyuncu KABUĞUNU ezdi → sahibi
                               //   kendi PlayerTPSController.TryKnockdown'ını uygular. Payload 21B: netId(1) + dışa yön
                               //   Vector3Full(12) + itme Float(4) + yerde kalma Float(4). H2C_PlayerKnockback=24 deseni
                               //   (NetPlayerBridge): kabukta TPS controller sanitize edilmiş — devirme SAHİBİNDE işlenir.
                               // v22 (Paket 5): düzen aynı; Stalker sabitlemesi ve Brute şarj çarpması da bu yoldan
                               //   (Stalker hold = 1,2 sn). Erken bırakma YOK (157 açılmadı).
                               // v25 (2026-10-11 Evrim, k35): sona kaynak Byte (0 = boss → direnç yok, 1 = zombi → sahibi
                               //   knockback direncini uygular: tam sürümde Sarsılmaz devrilmez). Payload 22B. (fixer) YALNIZ tam sürüm yazar
                               //   (demo 21B — eski biçim birebir); okuyucu hoşgörülü (bayt yoksa 0 = boss).
        H2C_BossHazard = 109,  // (2026-09-24) host reliable: boss ARKA YETENEK olayı (mayın bırak/fitil/patla/sön, gaz bulutu,
                               //   uyarı, temizle). Payload 13B: tur Byte + id UShort + pos PositionHalf + deger Float.
                               //   Client aynı BossTehlikeEvent'i uzak=true ile yeniden basar → BossTehlikeGorsel çizer.
                               //   Hasar YALNIZ host'ta (kabuk Health → H2C_PlayerDamaged sahibine taşır).

        // ---- MRS. FABULOUS (2. boss) dövüşü (110-117, 2026-09-30) — tek boss → netId TAŞINMAZ. NetBoss2Bridge (GameSession).
        // Matriark'tan (103-109) AYRI küme: iki boss aynı anda tasarımda yok ama köprüler/kabuklar birbirini yanlış bulmasın.
        // Host sim ağ bilmez (MrsFabulousBoss statik host olayları); client kabuğu aynı Sunum* metodlarıyla çizer.
        H2C_Boss2Phase = 110,  // host reliable: faz(1) → 0 = kapat (Durdur — client kabuk TAM restore), 1 = dövüş başladı:
                               //   maxHp Float (co-op ölçekli) + pos Vector3Full + yaw Float, 4 = geliş sinematiği: n(1) +
                               //   n × [netId(1) + ışınlanma pos Vector3Full(12)] (client YALNIZ kendi yuvasıyla ışınlanır).
        H2C_Boss2State = 111,  // host UNRELIABLE 15 Hz, 23B: seq UShort (DUVAR SAATİ ızgarası) + simPos Vector3Full + simYaw Float
                               //   + hp Float (MUTLAK) + hızOranı Byte (0..255) + bayrak(1: bit0-1 faz no, bit2 aura, bit3 ölüyor).
        H2C_Boss2Cast = 112,   // host reliable: sunum olayı. tur Byte (MrsFabulousBoss.OlayTuru) + a Byte (atış varyantı / yıldırım
                               //   hedef netId) + pos PositionHalf + değer Float. Olum da buradan (killerId yok — kill-feed 43'ten).
        H2C_Boss2Projectile = 113, // host reliable: güdümlü mermi çıktı. id UShort + çıkış half3 + hız half3 + hedef Byte
                               //   (netId, 254 = üs). Client KOZMETİK kopya uçurur; hasar host'ta.
        H2C_Boss2ProjectileEnd = 114, // host reliable: mermi söndü/çarptı. id UShort + nokta half3.
        C2H_Boss2HitClaim = 115, // client reliable: Mrs. Fabulous kabuğunu vurdum (106 düzeni). Host doğrular (oturumda mı, dövüş
                               //   akıyor mu, 0 < hasar ≤ 400 kırpılır, nokta sim pozuna ≤ 8 m), attackerId = gönderen.
        H2C_Boss2Curse = 116,  // host reliable (yayın): lanet uygulandı/bitti. netId Byte + uygula Bool + süre Float. Görsel
                               //   herkeste; hasar çarpanı + HUD simgesi + ilk-lanet bilgi kartı YALNIZ sahibinde (YerelLanet).
        H2C_Boss2Push = 117,   // host reliable, TEK HEDEF: nova itmesi. netId Byte + yön half3 + mesafe Float + süre Float →
                               //   sahibi PlayerTPSController.StartDash (sahip-otoriter hareket; 24/108 deseni).

        // ---- THE CROSSING GUARD (3. boss) dövüşü (118-123, 2026-10-02) — tek boss → netId TAŞINMAZ. NetBoss3Bridge (GameSession).
        // 110-117 düzeninin aynısı; host sim ağ bilmez (CrossingGuardBoss statik host olayları), client kabuğu aynı Sunum* metodlarıyla çizer.
        H2C_Boss3Phase = 118,  // host reliable: faz(1) → 0 = kapat, 1 = dövüş başladı: maxHp Float + pos Vector3Full + yaw Float,
                               //   4 = geliş sinematiği: n(1) + n × [netId(1) + ışınlanma pos Vector3Full(12)] (110 ile aynı).
        H2C_Boss3State = 119,  // host UNRELIABLE 15 Hz, 23B: seq UShort (DUVAR SAATİ ızgarası) + simPos Vector3Full + simYaw Float
                               //   + hp Float (MUTLAK) + hızOranı Byte + bayrak(1: bit0-1 faz no (lamba), bit3 ölüyor).
        H2C_Boss3Cast = 120,   // host reliable: sunum olayı. tur Byte (CrossingGuardBoss.OlayTuru) + a Byte + pos half3 + vektör half3
                               //   (yarık: yön×boy; ışınla: eski konum) + değer Float.
        H2C_Boss3SignFlight = 121, // host reliable: STOP levhası uçuşu. başlangıç/tepe/bitiş Vector3Full ×3 + yan Byte (0 = −1, 1 = +1)
                               //   + süre Float. Client aynı deterministik yolu yerelde çizer; vuruş host'ta.
        C2H_Boss3HitClaim = 122, // client reliable: Crossing Guard kabuğunu vurdum (115 düzeni: ≤400 kırpılır, nokta sim pozuna ≤ 9 m).
        H2C_Boss3PlayerMove = 123, // host reliable, TEK HEDEF (SendEventTo sahibine): tür Byte + netId Byte + yük —
                               //   0 = ışınla (özel saldırı): pos Vector3Full + kameraAnı Bool; 1 = it: yön half3 + mesafe Float + süre Float
                               //   (sahip-otoriter hareket). 2 BOŞ. FULL STOP devrilmesi = H2C_PlayerKnockdown (108, Matriark yolu).

        // ---- THE DOORMAN (4. boss) dövüşü (124-129, 2026-10-02) — tek boss → netId TAŞINMAZ. NetBoss4Bridge (GameSession).
        // 118-123 düzeninin aynısı + iki fark: (1) sunum olayları (126/129) host'un son durum paketine göre seq + ofs taşır → client
        // olayı kabuğun interpolasyonlu RENDER saatinde uygular (kombo olayları HEDEF oyuncuda anında); (2) oyuncu hareketi (128)
        // sahibine gider: çekme / tekmeyle savrulma / serbest / kalkan isabeti (yüzde ya da öldürücü hasar — sahibin Health'inde).
        H2C_Boss4Phase = 124,      // host reliable: faz(1) → 0 kapat, 1 başla (maxHp Float + pos Vector3Full + yaw Float), 4 sinematik (n + n×[netId + Vector3Full])
        H2C_Boss4State = 125,      // host UNRELIABLE 15 Hz, 32B: seq UShort + pos Vector3Full + yaw Float + hp Float + hız Byte + bayrak Byte
                                   //   + nişan PositionHalf + kalkanYaw Byte(+128) + kalkanPitch Byte(+128)
        H2C_Boss4Cast = 126,       // host reliable, 21B: tür Byte + a Byte + seq UShort + ofs Byte + pos PositionHalf + v PositionHalf + değer Float
                                   //   (client render saatinde uygular; kombo türleri HEDEF oyuncuda anında)
        C2H_Boss4HitClaim = 127,   // client reliable, 20B: hasar Float + kafa Bool + nokta PositionHalf + patlayıcı Bool + element Byte + tür Byte + kaynak PositionHalf
        H2C_Boss4PlayerMove = 128, // host reliable, TEK HEDEF (SendEventTo sahibine): tür Byte + netId Byte + yük
                                   //   (0 çek · 1 tekmele · 2 serbest · 3 yüzde hasar · 4 öldürücü hasar)
        H2C_Boss4Minigun = 129,    // host reliable: alt Byte + seq UShort + ofs Byte + seriNo UShort + (0: hedef Byte + nişan PositionHalf + f/dönme/seri Float×3 | 1: sonAtis UShort)

        // ---- yetenek otorite/relay (130-134, 2026-10-05) — reliable. NetAbilityBridge.Authority ----
        // Yazıcı/okuyucu/relay sırası birebir (tek yardımcı fonksiyon). ProtocolVersion bump'ı 3A'da (v16) — W0 yalnız enum değerleri.
        C2H_AbilityEffectClaim = 130, // client: yetenek CC/itme/infaz/mayın TALEBİ (batch; lokal CC client'ta YASAK — host uygular).
                                      //   Payload: abilityId ShortString + count Byte (1..16) + count × [kind Byte (AbilityEffectClaimKind) +
                                      //   id UShort (zombi netId; DetonateMine'da mayın NetSeq) + stun Byte (sn×20) + pushX UShort(half) +
                                      //   pushZ UShort(half)]. Host doğrular (gönderen-operatör, beyaz liste, mesafe, kırpma, hız freni).
        C2H_AbilityState = 131,       // client: süreli yetenek durumu (aura/stealth/taunt). Payload: netId Byte (İDDİA — host gönderenden
                                      //   çözer) + abilityId ShortString + flags Byte (bit0 active, bit1 hold, bit2 replaced, bit3 extended) +
                                      //   duration UShort(half) + value UShort(half). Host stealth/taunt etkisini buradan uygular.
        H2C_AbilityState = 132,       // host relay: 131 ile BİREBİR aynı düzen (netId otoriter) → kabukta durum görseli (remote=true).
        C2H_TerrainScanReq = 133,     // client: Av İçgüdüsü host taraması isteği. Payload: range UShort(half). En çok saniyede bir.
        H2C_TerrainScanResult = 134,  // host, TEK HEDEF (SendEventTo isteyene): count Byte (≤48) + count × pos PositionHalf.

        // ---- upgrade senkronu (135-141, 2026-10-06, v17) — NetAbilityBridge.Upgrades (W1-G1) ----
        C2H_UpgradeState = 135,   // client RELIABLE: TAM durum. seq UShort · rankCount Byte (≤8) · rankCount×[abilityNetIndex Byte · rank Byte]
                                  //   · wuCount Byte (≤64) · wuCount×[weaponKey Byte (NetWeaponCatalog id) · upgradeNetIndex UShort · stacks Byte].
                                  //   İstemci kirli bayrakla en çok 4 Hz EN SON durumu yollar; sahne hazır olunca (BeginRun) bir kez (boş da olsa).
        H2C_UpgradeState = 136,   // host RELIABLE → herkes: netId Byte + 135 gövdesi (BİREBİR aynı yazıcı/okuyucu). Host kendi durumunu da yollar;
                                  //   client durumunu host'un TEMİZLENMİŞ (kırpılmış) hâliyle relay eder.
        H2C_TeamScanMarks = 137,  // host UNRELIABLE → herkes: ownerNetId Byte · mult half · duration half · count Byte (≤48) · count × zombieNetId UShort
        C2H_UpgradeFx = 138,      // client → host: op Byte · keyHash UInt (FNV-1a) · a PositionHalf · b PositionHalf · value half · duration half
                                  //   · targetKind Byte (0 konum, 1 sahibin kendisi, 2 zombi, 3 oyuncu) · targetId UShort (zombi netId / oyuncu netId).
                                  //   KANAL: Attach/Detach → RELIABLE (SendEventToHost); Play/Area/Line/Sound → UNRELIABLE (SendStateToHost).
        H2C_UpgradeFx = 139,      // host → diğerleri: ownerNetId Byte + 138 gövdesi; aynı kanal kuralı (BroadcastEvent / BroadcastState).
        C2H_ArmorSuppress = 140,  // client RELIABLE: Kır-Aç. zombieNetId UShort · seconds half · claimId ShortString ("wup:sig_levye_kir_ac")
        H2C_ArmorSuppress = 141,  // host RELIABLE → herkes (gönderen hariç): zombieNetId UShort · seconds half

        // ---- mermi sistemi (142-145, 2026-10-06, v18) ----
        C2H_ItemClaim = 142,      // client RELIABLE: silah alma TALEBİ (hakemli; envanter talep anında DEĞİŞMEZ). Payload: id UShort.
        H2C_ItemClaim = 143,      // host RELIABLE: id UShort · winner ULong. Kazanç → herkese (BroadcastEvent; herkes Consume(id) eder);
                                  //   red (eşya yok/silah değil) → yalnız gönderene winner = 0 (SendEventTo).
        C2H_WeaponReload = 144,   // client RELIABLE: doldurma animasyonu relay'i. Payload: flags Byte (bit0 iptal) · route Byte (ReloadRoute)
                                  //   · süre Byte (sn×50). Host netId'yi GÖNDERENDEN çözer; kendi kabuğunda da oynatır.
        H2C_WeaponReload = 145,   // host RELIABLE → herkes (gönderen hariç): netId Byte + 144 gövdesi (BİREBİR aynı düzen).

        // ---- laptop/kart temposu (146-147, 2026-10-06, v18) — NetAbilityBridge.Laptop ----
        C2H_LaptopClaimIdx = 146, // client RELIABLE: silahlı laptop claim TALEBİ. claimIdx Byte. Host doğrular (silahlı + henüz alınmamış);
                                  //   kabulde PerformClaim yayını, "zaten alınmış"ta H2C_LaptopState yeniden yayını.
        H2C_LaptopState = 147,    // host RELIABLE → herkes: claims Byte · count Byte (=7) · count × tier Byte (0 kilitli, 1..3). Tam ve idempotent durum.

        // ---- zombi kimliği / şampiyon / havuz planı (148-151, 2026-10-06, v19 — Paket 2) — NetZombieBridge ----
        H2C_ZombieKimlik = 148,     // host RELIABLE → herkes, batch: count Byte (1..75; v21'de 1..100) + count × [netId UShort · typeIdx Byte · stil Byte
                                    //   (255 = stilsiz) · tohum Byte · bayrak Byte (bit0 elit, bit1 zırhlı görünüm) · sampiyon UShort (ChampionAffix)
                                    //   · rezerv UShort (0; K11 ekipman)] = 10 B/kayıt. netId İLK atandığı tick'te SNAPSHOT'TAN ÖNCE; ≥10 sn akış dışı
                                    //   kalıp dönen kayıtta tazelenir. Client netId önbelleğinde tutar (kabuk yeniden kurulunca yeniden uygular);
                                    //   44 (ölüm/kaldırma) siler.
                                    // v22 (Paket 5): 10 → 13 B/kayıt. rezerv UShort → `donanim` UShort (takılı ekipman yuva maskesi, host
                                    //   seçer — ZombieProfile.donanim) · + `kirik` UShort (gönderim anındaki kopuk yuva maskesi) · + `durum`
                                    //   Byte (bit0 düz zırh kırık · bit1 silah yağmalandı). Okuyucu `kirik`'i önbelleğe OR'lar (monoton) ve
                                    //   SESSİZ uygular (yeniden kurulum yok); `donanim` farkı mevcut yenidenKur yolundan geçer.
                                    // v25 (2026-10-11 k01): `sampiyon` UShort'unun ÜST baytı (bit8-15) = DALGA CAN KODU (ZombieProfile.gucCanKodu,
                                    //   ×0,01; 0 = ×1) — kabuk host'un MaxHp'sini kurar. Boyut aynı (13 B); okuyucu alt baytı Hepsi ile maskeler.
                                    //   (2026-10-12 denge) adım ×0,02 (tavan ×5,1) — kodlama/çözme tek yerde (ZombieProfile.GucCanAdimi), v25 yayımlanmadığı
                                    //   için sürüm artmadı; host ve client aynı build.
        H2C_ZombieBlast = 149,      // host RELIABLE → herkes: netId UShort (0xFFFF = yok) · pos PositionHalf · tür Byte (0 = Patlayan şampiyon;
                                    //   1 = K11 benzin bidonu AYRILDI) · yarıçap Byte (×0.1 m). SALT GÖRSEL/SES — hasar host'ta.
                                    // v22 (Paket 5): tür 1 = SIRT BİDONU patlaması (genel bidon — ZombieEkipmanPatlamasi). Palyaço
                                    //   varili 149 DEĞİL, DoExplode → H2C_Explosion (58) yolundan.
        H2C_ZombieHavuzPlani = 150, // host RELIABLE → herkes (yalnız tam sürüm): count Byte (1..64) + count × [typeIdx Byte · hedef Byte (1..255)] —
                                    //   host'un avare/dalga havuz planı; client PrewarmExtra ile aynı tipleri ısıtır.
        // 151 Paket 2'ye ayrıldı (kullanılmıyor). H2C_Snapshot (200) v19: zombi kaydı 17 B — sona DAVRANIŞ baytı (bit0-1 alertness,
        //   bit2-4 dormant poz, bit5 heykel, bit6 şüpheli, bit7 rezerv); başlıktaki ikinci UShort = HEYKEL OLMAYAN canlı sayısı.
        // ---- Paket 3 (2026-10-06, v20) — YENİ MESAJ YOK. H2C_ZombieCue (92) yeni kind'lar: 6 = eskalasyon (a = ZombieEscalation,
        //   b = varyant) · 7 = alarm çığlığı (a = 2, b = 50: 1 sn geçerlilik) · 8 = yerinde dönüş (a = 0..7: sol 45/90/135/180,
        //   sağ 45/90/135/180; b = 0). H2C_Snapshot (200) davranış baytı: bit2-4 = ilgi noktası pozu (Sit/Wall/Crouch/Feeding),
        //   bit6 = grubun şüpheli "?" ikon taşıyıcısı. Bu paket mesaj id'si ALMAZ (152-155 Paket 4).
        // ---- kalıntı / Leşçi (152-155, 2026-10-06, v21 — Paket 4) — NetKalintiKoprusu ----
        //   Kalıntının KENDİSİ mesaj taşımaz: her makine H2C_EnemyDied'dan (43; victimNetId != 0xFFFF) aynı kuralla üretir (KalintiSistemi).
        //   Paket 3 (v20) mesaj id'si almadı. Yeme DÖNGÜSÜ snapshot davranış baytında (bit2-4 poz = 4 Feeding) — mesaj değil.
        H2C_LesciYeme = 152,      // host RELIABLE → herkes: lesciNetId UShort (0xFFFF = yok) · durum Byte (0 bıraktı / 1 hedefledi / 2 yiyor)
                                  //   · kalıntı pos PositionHalf — 9 B. SALT KOZMETİK kenar + client kalıntı iğnesi (ömür paritesi).
        H2C_KalintiYendi = 153,   // host RELIABLE → herkes: lesciNetId UShort · kalıntı pos PositionHalf · yığın Byte · ölçek Byte (×64) — 10 B.
                                  //   client: pos'a en yakın (≤0.6 m) yerel kalıntı kalkar; kabuğa yığın (MaxHp aynası) + ölçek uygulanır.
        // 154-155 Paket 4'e ayrıldı (kullanılmıyor).

        // ---- zombi hamlesi (156, 2026-10-07, v22 — Paket 5) — NetZombieBridge (W1-C iskeleti + HamleIsaretiYayinla ANA dosyada; S4 kullanımı Hamle partial'ı) ----
        H2C_ZombieHamle = 156,    // host RELIABLE → herkes, batch (50 ms): count Byte + count × [netId UShort · olay Byte (ZombieHamleOlay)
                                  //   · a PositionHalf · b PositionHalf · sure Byte (×0.02 s) · param Byte] = 17 B/kayıt.
                                  //   Olaylar: 0 SarjHazirlik (a başlangıç, b hat sonu) · 1 SarjBasla · 2 SarjBitti (param bit0 duvar) ·
                                  //   3 AtisKilit (b iniş) · 4 AtisBirak (a çıkış, b iniş, sure uçuş T, param tepe×10 dm) · 5 KoniHazirlik
                                  //   (a ağız, b yön noktası, param yarım açı°) · 6 Iptal (param hamle türü) · 7 KabarmaHazirlik (a çıkış
                                  //   noktası, sure) · 8 Isaret (genel; param = şekil<<4 | stil, a pos, b yön noktası, sure).
                                  //   Client işleyicisi aynı ZombieHamleEvent'i ve ilgili ZeminIsaretEvent'i YEREL üretir — zemin
                                  //   işaretleri ağda AYRICA taşınmaz. İşaretin pos/yaw/boy/en'i TEK fonksiyondan: ZombieHamleParam.
                                  //   IsaretGeometri (host yerel yayını ve client aynı fonksiyonu çağırır; Isaret'te boy = yatay |b − a|,
                                  //   en ağda YOK → şekil varsayılanı). SALT GÖRSEL/SES: hasar/otorite bu yoldan GEÇMEZ.
                                  //   (Kanalcı yeraltı İZ damgaları ağsız: her makine yeraltı durumundan yerel türetir.)

        // ---- yeniden bağlanma dünya durumu (157, 2026-10-09, v24) — NetItemBridge ----
        H2C_KontrolNoktasi = 158, // (2026-10-09 aşama 3) host RELIABLE → herkes: koşu kontrol noktası (KosuKontrolNoktasi.Yaz — runId ULong ·
                                  //   dalga Byte · bayrak Byte [ara/boss/araBossYenilmedi/laptopAlindi/dusukGuc(16, 2026-10-11)] · üs canı Float · claim Byte · 7 kademe ·
                                  //   altın Int). Faz geçişi / laptop claim / savunma değişiminde. Host göçünde yeni host bu kopyadan sürdürür.
        // ---- (2026-10-11 Evrim, v25 — yayımlanmamış sürüm, numara artmadı) müttefik etkisi + dünya objesi hareketi — NetAbilityBridge.Evrim ----
        C2H_AllyEffect = 159,     // client RELIABLE: evrim yolunun TAKIM ARKADAŞINA etkisi (Doktor F-A Dart / Kain Q-B Kurtarma Kancası…).
                                  //   Payload: hedefNetId Byte · abilityId ShortString · guc half · nokta PositionHalf · deger half.
                                  //   Host doğrular (EvrimAgKurallari.MuttefikKurali: gönderen-operatör + etkin klonda kapı parametresi +
                                  //   gönderen↔hedef kabuk mesafesi + (gönderen, yetenek) hız freni), host yan etkisini koşar (ör. grab bırak),
                                  //   160'ı YALNIZ hedefe yollar (hedef host'sa lokal uygular). Hasar/CC TAŞIMAZ (onlar 41/130).
        H2C_AllyEffect = 160,     // host RELIABLE → YALNIZ hedef (SendEventTo): kaynakNetId Byte + 159 gövdesi (BİREBİR aynı yazıcı/okuyucu).
                                  //   Hedefin makinesi kayıtlı işleyiciyi koşar (iyileşme/çekilme SAHİBİNDE — client-auth oyuncu durumu).
        H2C_AbilityWorldMove = 161, // host UNRELIABLE (State kanalı) → herkes: host'ta yaşayan dünya objesinin YENİ konumu (Kain F-B Yürüyen Yem).
                                  //   Payload: kind Byte (100 ile aynı: 0 mayın, 1 yem) · seq UShort · pos PositionHalf = 6 B. Gövde başına ≤ 5 Hz
                                  //   (kısıcı NetAbilityBridge.Evrim). Alıcı uzak gövdeyi YUMUŞATARAK taşır; bilinmeyen seq yok sayılır
                                  //   (kaldırma 100 reliable — sırasız gelen bayat hareket gövdeyi geri getiremez). Otorite/hasar TAŞIMAZ.
        H2C_ItemDurum = 157,      // host RELIABLE → YALNIZ dönen oyuncu (SendEventTo, BeginRun'dan önce), parçalı: seedSayisi UShort
                                  //   (yalnız ilk parçada > 0) + ceil(seedSayisi/8) bayt bit kümesi (1 = seed eşyası artık YOK → Consume)
                                  //   + adet Byte + adet × H2C_ItemDrop kaydı (id UShort · kind Byte · idx Byte · mag UShort · reserve UShort ·
                                  //   pos PositionHalf · vel PositionHalf [yerleşimde x = kalan ömür]). Parça başına ≤ 60 dinamik eşya.

        // ---- (2026-10-18) ATILABİLİRLER 170-177 — el bombası / molotof / boru bombası (AtilabilirSistemi.Ag.cs; yazıcı/okuyucu orada BİRLİKTE).
        //      Aralık 170-179 atılabilirlere ayrıldı (178-179 boş); 162-169 başka paketlere bırakıldı. Hepsi RELIABLE. HOST-OTORİTER:
        //      cep sayaçları + doğrulama + simülasyon + hasar host'ta; uçuş deterministik (başlangıç + sonuç taşınır, yol taşınmaz).
        C2H_AtilabilirAt = 170,      // client: seq Byte · tür Byte · çıkış Vector3Full · hız Vector3Full (26 B). Host doğrular (cep, bekleme,
                                     //   |hız|, kabuk göğsüne mesafe, downed) → 171 herkese + 173 sahibine; red → yalnız 173 (bit0).
        H2C_AtilabilirUcus = 171,    // host → herkes: id UShort · tür Byte · sahipNetId Byte · seq Byte · çıkış Vector3Full · hız Vector3Full
                                     //   (29 B). Sahip tahminini seq ile host id'sine bağlar; diğerleri kozmetik uçuş + kabukta kol animasyonu.
        H2C_AtilabilirSonuc = 172,   // host → herkes: id UShort · tür Byte · olay Byte (0 patladı · 1 molotof kırıldı · 2 boru bip başladı) ·
                                     //   konum PositionHalf · sahipNetId Byte · vurulan Byte · ölen Byte · toplam hasar UShort (15 B). SALT GÖRSEL/ÖZET.
        H2C_AtilabilirCep = 173,     // host → YALNIZ sahibi (SendEventTo): adet×3 Byte · seq Byte · bayrak Byte (bit0 seq reddedildi ·
                                     //   bit1 durum aktarımı — fırlatma yanıtı değil). Client tahmini sayacı bununla düzeltir.
        C2H_AtilabilirCepIste = 174, // client: boş — sahnem hazır, cebimi yolla ("isteyen sorar"; host ayrıca PlayerJoined/PeerRejoined/AllPlayersReady'de iter).
        H2C_AtilabilirDusus = 175,   // host → herkes (dolu cep reddinde yalnız talep edene): id UShort · tür Byte · zemin PositionHalf ·
                                     //   ömür Byte (sn) · bayrak Byte (bit0 dünya loot'u → beacon) (11 B).
        C2H_AtilabilirAl = 176,      // client: id UShort — iyimser gizledi, host hakem (EnemyDropSystem 89 deseni).
        H2C_AtilabilirAlindi = 177,  // host → herkes: id UShort · tür Byte · kazanan ULong (11 B). Sayı 173'ten; kazanan bildirimi gösterir.

        // ---- (2026-10-18) TEKRAR OYNAMA PAKETİ — reliable. Aralıklar iş başına ayrıldı (paralel geliştirme); gövde biçimi her sistemin
        //      kendi .Ag dosyasında belgelidir. Kullanılmayan numara boş kalır (ileride aynı iş için).
        // 178-179 SİLAH KİLİDİ (SilahKilidi / SilahKilidiSistemi)
        H2C_SilahKilitleri = 178,    // host → herkes / yeni katılana: host'un açık silah listesi (client dünya loot'unu host'un havuzuyla üretsin).
        C2H_SilahKilitleriIste = 179, // client → host: boş — sahnem açıldı, loot maskesini yolla ("isteyen sorar"; cevap 178).
        // 180-183 LAPTOP: savunma çatalı + altınla kart yeniden çekme
        H2C_LaptopSavunmaSecenek = 180,  // host → claim edene: iki savunma seçeneği.
        C2H_LaptopSavunmaSec = 181,      // client → host: seçilen savunma.
        C2H_KartYenidenCek = 182,        // client → host: laptop kartlarını altınla yeniden çek.
        H2C_KartYenidenCekildi = 183,    // host → isteyen: yeni kartlar + güncel altın / fiyat.
        // 184-189 SONSUZ KUŞATMA + LANETLER (dost ateşi dahil)
        H2C_SonsuzMod = 184,         // host → herkes: sonsuz kuşatma başladı / dalga ölçeği.
        H2C_LanetSecimi = 185,       // host → herkes: koşunun lanet bit maskesi (lobi/koşu başı).
        C2H_DostAtesiClaim = 186,    // client → host: takım arkadaşına isabet iddiası (dost ateşi laneti açıkken).
        H2C_DostAtesiHasar = 187,    // host → herkes: dost ateşi hasarı uygulandı.
        Rezerve188 = 188,
        Rezerve189 = 189,
        // 190-191 KOZMETİK (operatör görünüm varyantı, lobi çerçevesi, unvan)
        C2H_Kozmetik = 190,          // client → host: seçili görünüm / çerçeve / unvan.
        H2C_Kozmetik = 191,          // host → herkes: oyuncunun kozmetiği (geç katılana da).
        // 192-193 (2026-10-18 yetenek hissi WP-C) YETENEK GERİ BİLDİRİMİ — yazıcı/okuyucu NetAbilityBridge.Geribildirim.cs (tek fonksiyon çiftleri).
        H2C_YetenekSonuc = 192,      // host RELIABLE, tür Byte: 0 ÖLÜM → HERKES, ölüm ANINDA (44/43'ten önce varır): netId UShort · itki k Byte (×50) ·
                                     //   ek uzuv maskesi Byte · sahipNetId Byte (255 = yok) · bayrak Byte (bit0 kesin) · abilityId ShortString — her makinede
                                     //   ragdoll sertleşir + ek uzuv kopar; sahibi besleme ikonu / ×N / istatistik sayar. 1 SONUÇ → YALNIZ SAHİBİ (host'ta
                                     //   koşan mayın/yem/yıkım): abilityId ShortString · element Byte · n Byte · n × [netId UShort · miktar half]. Salt görsel/aidiyet.
        C2H_YetenekIsabet = 193,     // client RELIABLE → host, claim'den (41) HEMEN ÖNCE: abilityId ShortString · tür Byte (0 patlama · 1 darbe · 2 infaz · 3 DoT)
                                     //   · n Byte (≤48) · n × zombi netId UShort. Host ≤0.2 sn içindeki öldürücü claim'i yetenek öldürmesi sayar (192 ÖLÜM). Hasar YOK.
        // 195-196 (2026-10-18 yetenek hissi WP-D) — 196 boş (aynı iş için ayrıldı)
        H2C_YikimIsaretleri = 195,   // host RELIABLE → herkes: Yıkım Hattı şarj ön işaretleri (YikimHattiIsaretleri) — adet Byte (1..24) ·
                                     //   işaret yarıçapı UShort (half) · adet × [konum PositionHalf · kalan gecikme UShort (×0,01 sn)]. Salt görsel.
        // 197 (2026-10-18 yetenek hissi WP-E)
        AbilityFxBurst = 197,        // İKİ YÖNLÜ (99 Ping deseni), reliable: ağa gitmeyen yetenek tek-atımı — tür 0 İŞARET ANI (Aşındırıcı Doku
                                     //   tam aşınma), tür 1 NABIZ (Kain Av İçgüdüsü taraması). tür Byte · abilityId ShortString · ownerNetId Byte ·
                                     //   [tür 0: zombieNetId UShort | tür 1: merkez PositionHalf]. Host üyelik + sahipliği doğrular, ownerNetId'yi
                                     //   gönderenden yazar, nabzı kabuğa ≤ 15 m kırpar, gönderen hariç yayar. Alıcı AbilityRemoteBurstEvent → sahibin
                                     //   evrim görseli. Salt görsel. Yazıcı/okuyucu NetAbilityBridge.Imza.cs (tek fonksiyon çifti).

        // ---- run / wave / ekonomi (60-79) — reliable ----
        H2C_RunPhase = 60,     // assault/scavenge/recall fazı
        H2C_WaveProgress = 61,
        H2C_RunEnd = 62,
        H2C_GoldChanged = 63,  // ortak havuz senkron düzeltmesi (satın almada host toplamı yollar)
        H2C_UpgradeUnlocked = 64, // (upgradeId, fiyat, yeni gold toplamı) — client HUD/cüzdan/shop günceller
        C2H_ChestOpened = 65,  // client chest açtı → host doğrular + yayınlar
        H2C_ChestOpened = 66,  // herkes: chest açıldı → her client KENDİ reward kartlarını lokal üretir (kişisel reward)
        C2H_BuyUpgrade = 67,   // client shop'tan satın alma isteği (upgradeId) → host gold doğrular
        H2C_BrainPhase = 68,   // brain faz değişimi (HUD uyarısı)
        H2C_BaseHp = 69,       // base/brain HP değişti (hpPercent + destroyed + fromDrain) → client barı OTORİTER değere çeker
        C2H_PoiSwitch = 70,    // client şartel çekti (switch pos) → host doğrular, PowerRestore'u OTORİTER brain'e uygular
        H2C_BrainFx = 71,      // brain upgrade kozmetiği (upgradeId + pos) → client aynı VFX'i lokal oynatır (hasar YOK)
        H2C_BasePower = 72,    // (2026-10-11, v24 — yayımlanmamış sürüm, numara artmadı) host RELIABLE → herkes: üs GÜÇ durumu (yaşayan üs, yalnız tam
                               //   sürüm). Bayrak Byte: bit0 düşük güç · bit1 şartel yeniden açtı · bit2 sessiz (durum aktarımı — toast yok).
                               //   Değişimde yayın; yeniden bağlanan oyuncuya OnPeerRejoined sessiz bitle tekrar yollar. Client BasePowerEvent basar.
        H2C_EvrimTeklifi = 73, // (2026-10-11 Evrim, v25 — yayımlanmamış sürüm) host RELIABLE → herkes: ARA BOSS YENİLDİ → evrim teklifi (yalnız tam
                               //   sürüm). Payload: teklifSayisi Byte (1..3 = koşuda verilen toplam teklif). Her makine KENDİ teklifini lokal açar
                               //   (kart seçimi kişisel; seçim 135 ile host'a). Kaçıran/dönen oyuncu sayıyı kontrol noktasından (158 bit 5-6) alır.
                               //   (fixer) 158 bayrak bit 7 = son teklif o kontrol noktasının dalgasının boss'undan (göçte yeniden oynanan kapı
                               //   ikinci teklif saymaz) — 158 bayrak baytı artık DOLU (bit 0-7).
        H2C_PoiSwitchUsed = 74, // (2026-10-12, v25 — yayımlanmamış sürüm, numara artmadı) host RELIABLE → herkes: ŞARTEL KULLANILDI. Payload:
                               //   şartel kök konumu PositionHalf (6 B; client ≤3 m eşler — C2H_PoiSwitch 70 ile aynı kural). Client şarteli
                               //   "kullanıldı" işaretler (PoiBase.KullanildiIsaretle — etki YENİDEN uygulanmaz; işaret ışığı/harita ikonu söner).
                               //   Sıfırlama ağsız: scavenge girişi (RunPhase 1, 60 relay'i) her makinede yerel. Dönen oyuncuya OnPeerRejoined
                               //   RunPhase'ten SONRA kullanılmış şarteller için tekrar yollanır. Demo + tam sürümde aynı (yalnız görsel durum).
        H2C_DalgaCephesi = 75, // (2026-10-15, v28 dalga temposu) host RELIABLE → herkes, 12 B: YÖNLÜ AKIN uyarısı. dalga Byte · puls Byte
                               //   (0 açılış / 1 kanat) · açı UShort (0..65535 ↔ 0..360°, pusula 0 = +Z kuzey) · merkez PositionHalf · uyarı Byte
                               //   (sn ×10) · tip Byte (spawner _datas index'i, 255 = yok). Client aynı DalgaCepheEvent'i uzak=true ile yerel basar
                               //   (kart + ok + kükreme). Yeniden bağlanmada TEKRARLANMAZ (anlık uyarı). Yazıcı/okuyucu NetGameBridge.
        C2H_WupEfekt = 76,     // (2026-10-15 MP buff görünürlüğü, v29) client RELIABLE: SİLAH UPGRADE ETKİSİ ateşlendi — GENEL kanal (yeni etki =
                               //   yeni TÜR baytı, yeni mesaj kimliği DEĞİL). tür Byte + türe göre gövde. Tür 1 FIRLATMA (kozmetik uçan görsel:
                               //   Kesik Dalgası / Balta-Mızrak Fırlatma / Bumerang — 27 B gövde) · tür 2 KANAMA (zombiNetId UShort — client'ın
                               //   imza kanaması; host kendi zombisinde ZombieBleedEvent basar, 92 CueBleed herkese taşır) · tür 3 EL GİZLE (silah
                               //   Byte · sol el Byte · süre half — fırlatılan / kırılan silahın modeli kabuğun elinde de gizlenir). Host gönderen netId'sini
                               //   GÖNDERENDEN çözer, jeton kovası + imza sahipliği + kabuk mesafesi doğrular. HASAR YOK (hasar 41 HitClaim yolunda).
                               //   Yazıcı/okuyucu NetMeleeBridge.WupEfekt.cs (tek fonksiyon çifti).
        H2C_WupEfekt = 77,     // (2026-10-15 MP buff görünürlüğü, v29) host RELIABLE → herkes (client'ınki gönderen hariç): sahipNetId Byte + 76
                               //   gövdesi (BİREBİR aynı yazıcı/okuyucu). Alıcı kozmetik replikayı oynatır (MeleeThrowSystem.Throw hasar 0).
        H2C_BitisSinematigi = 78, // (2026-10-16 bitiş sinematiği, v30) host RELIABLE → herkes, 4 B: son boss yenildi, zafer panelinden önce KAÇIŞ
                               //   sinematiği başladı. tohum Int (yıldırım rastgeleliği). Her makine BitisSinematigi'ni yerel oynatır (kamera, helikopter,
                               //   aktörler, efektler — yerleşim sahne fiziğinden deterministik); host sürü/öldürme/dokunulmazlığı yürütür, bitince
                               //   62 H2C_RunEnd normal akar (gelince client sinematiği de kapanır). Yazıcı/okuyucu NetGameBridge.

        // ---- snapshot (200+) — unreliable (State kanalı) ----
        H2C_Snapshot = 200,    // tick'li dünya durumu (zombiler + host-mermiler) — W3
                               // v22 (Paket 5): düzen aynı; zombi kaydının DAVRANIŞ baytında bit7 = StalkerGizli
                               //   (ZombieBehaviorBits.StalkerGizli — Stalker yaklaşırken yarı saydam).
    }
}
