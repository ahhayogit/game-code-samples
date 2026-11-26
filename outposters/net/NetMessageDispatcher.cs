using System;
using UnityEngine;

namespace Outposters.Online.Net
{
    /// <summary>
    /// W2a — mesaj tipi → handler yönlendirici (CLAUDE.md event yolu). Gönderen, dinleyeni bilmez:
    /// sistemler kendi mesaj tiplerine <see cref="Register"/> olur (Sandbox köprüleri dahil — asmdef yönü
    /// Sandbox→Online olduğu için oyun tarafı buraya erişebilir, tersi yok).
    /// Handler imzası: (senderSteamId, reader). Reader paketin tip byte'ından SONRASINA konumludur.
    /// </summary>
    public sealed class NetMessageDispatcher
    {
        readonly Action<ulong, NetReader>[] _handlers = new Action<ulong, NetReader>[256];
        readonly bool[] _warnedNoHandler = new bool[256]; // tip başına TEK uyarı (15Hz PlayerState spam'i log'u boğuyordu)
        readonly NetReader _reader = new NetReader(); // tek reader yeniden kullanılır (main thread)

        public void Register(NetMessageType type, Action<ulong, NetReader> handler)
        {
            int i = (int)type;
            if (_handlers[i] != null)
                Debug.LogWarning($"[Net] {type} handler'ı ÜZERİNE yazılıyor (çift kayıt?).");
            _handlers[i] = handler;
            _warnedNoHandler[i] = false; // yeniden kayıt → diagnostik yeniden kurulur
        }

        public void Unregister(NetMessageType type) => _handlers[(int)type] = null;

        /// <summary>Ham paketi çöz: ilk byte tip, kalanı payload. Bilinmeyen tip sessizce loglanır (oyunu düşürmez).</summary>
        public void Dispatch(ulong sender, byte[] data)
        {
            if (data == null || data.Length < 1) return;
            var handler = _handlers[data[0]];
            if (handler == null)
            {
                if (!_warnedNoHandler[data[0]])
                {
                    _warnedNoHandler[data[0]] = true;
                    Debug.LogWarning($"[Net] Handler'sız mesaj: {(NetMessageType)data[0]} (sender {sender}) — bu tip için bir daha loglanmaz.");
                }
                return;
            }
            _reader.Attach(data, 1, data.Length - 1);
            try { handler(sender, _reader); }
            catch (Exception e) { Debug.LogError($"[Net] {(NetMessageType)data[0]} handler hatası: {e}"); }
            if (_reader.Overflowed)
                Debug.LogWarning($"[Net] {(NetMessageType)data[0]} paketi kısa/bozuk okundu (sender {sender}).");
        }
    }
}
