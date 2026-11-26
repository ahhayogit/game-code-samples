using Steamworks;
using Steamworks.Data;

namespace Outposters.Online.Net
{
    /// <summary>
    /// W2a — GAMEPLAY transport'u (CLAUDE.md: Steam P2P, 2 kanal). Kanal 0 = Event (reliable, sıralı):
    /// oturum + discrete olaylar. Kanal 1 = State (unreliable): PlayerState + snapshot — kaybolan paket
    /// dert değil, yenisi geliyor. Davet trafiği ayrı kanalda (SteamP2PTransport, kanal 7) — izole.
    ///
    /// P2P oturum kabulü SteamP2PTransport'un accept callback'inde (oturum kullanıcı-bazlı, kanal-bazlı değil;
    /// aynı kabul tüm kanalları kapsar). Bu sınıf sadece gönderir + poll eder.
    /// </summary>
    public sealed class GameNetTransport
    {
        public const int EventChannel = 0;   // reliable
        public const int StateChannel = 1;   // unreliable

        readonly NetMessageDispatcher _dispatcher;

        public GameNetTransport(NetMessageDispatcher dispatcher) => _dispatcher = dispatcher;

        /// <summary>Reliable event mesajı (kanal 0). writer İLK byte olarak tip İÇERMEZ — burada başa eklenir.</summary>
        public bool SendEvent(ulong target, NetMessageType type, NetWriter payload)
            => Send(target, type, payload, EventChannel, P2PSend.Reliable);

        /// <summary>Unreliable durum mesajı (kanal 1). Kayıp tolere edilir (snapshot/PlayerState).</summary>
        public bool SendState(ulong target, NetMessageType type, NetWriter payload)
            => Send(target, type, payload, StateChannel, P2PSend.UnreliableNoDelay);

        bool Send(ulong target, NetMessageType type, NetWriter payload, int channel, P2PSend mode)
        {
            if (!SteamClient.IsValid || target == 0) return false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (DevKesintiAktif) return false;   // test: bu makinenin bağlantısı "koptu" — giden her şey düşer
#endif
            // tip byte'ı + payload tek pakete (küçük paketler; alloc kabul — optimize gerekirse W5'te ölç)
            int payloadLen = payload?.Length ?? 0;
            var data = new byte[1 + payloadLen];
            data[0] = (byte)type;
            if (payloadLen > 0)
                System.Buffer.BlockCopy(payload.ToArray(), 0, data, 1, payloadLen);
            return SteamNetworking.SendP2PPacket(target, data, data.Length, channel, mode);
        }

        /// <summary>
        /// (2026-09-07) Bir paket ALINDI — gönderenin steamId'si. NetworkSession bunu "host'tan son paket"
        /// damgası için kullanıyor: client'ın host kaybını fark etmesinin TEK yolu bu, çünkü Steam lobi
        /// çıkış olayı client'a gelmiyor (OnLobbyMemberLeft host-only) ve P2P ConnectionFailed yalnız
        /// DAVET kanalına bağlı — gameplay transport'u o sinyali hiç görmüyor.
        /// </summary>
        public System.Action<ulong> PacketFrom;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        // ── TEST: BAĞLANTI KESİNTİSİ (2026-10-09) ─────────────────────────────────────────────────────
        // Yeniden bağlanma / host göçü iki makinesiz ve kablo çekmeden test edilemez. Bu süre boyunca bu makinenin OYUN kanalları
        // (0/1) iki yönde de sessizce düşer — karşı taraf gerçek bir P2P kopmasıyla aynı sessizliği görür. Lobi (Steam matchmaking)
        // ve davet kanalı (7) etkilenmez. Shipping build'e derlenmez. Tetik: NetPlayerBridge ▸ MpTani (F8).
        static float s_devKesintiBitis;
        public static bool DevKesintiAktif => UnityEngine.Time.unscaledTime < s_devKesintiBitis;
        public static float DevKesintiKalan => UnityEngine.Mathf.Max(0f, s_devKesintiBitis - UnityEngine.Time.unscaledTime);
        public static void DevKesintiBaslat(float saniye) => s_devKesintiBitis = UnityEngine.Time.unscaledTime + saniye;
        public static void DevKesintiBitir() => s_devKesintiBitis = 0f;
#endif

        /// <summary>Her frame: iki kanalı da boşalt → dispatcher. (NetworkSession.Update çağırır.)</summary>
        public void Poll()
        {
            if (!SteamClient.IsValid) return;
            PollChannel(EventChannel);
            PollChannel(StateChannel);
        }

        void PollChannel(int channel)
        {
            while (SteamNetworking.IsP2PPacketAvailable(channel))
            {
                P2Packet? p = SteamNetworking.ReadP2PPacket(channel);
                if (!p.HasValue) break;
                var pkt = p.Value;
                if (pkt.Data != null && pkt.Data.Length > 0)
                {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    if (DevKesintiAktif) continue;   // test: gelen her şey de düşer (kuyruk boşaltılır ki kesinti sonrası bayat yığın gelmesin)
#endif
                    PacketFrom?.Invoke(pkt.SteamId.Value);   // canlılık damgası (bkz. PacketFrom)
                    _dispatcher.Dispatch(pkt.SteamId.Value, pkt.Data);
                }
            }
        }
    }
}
