using UnityEngine;

namespace Outposters.Online.Net
{
    /// <summary>
    /// W2a — elle binary yazıcı (CLAUDE.md mesaj katmanı). Büyüyen byte buffer; alloc'u azaltmak için
    /// yeniden kullanılabilir (<see cref="Reset"/>). Write/Read sırası NetReader ile BİREBİR aynı olmalı.
    /// Quantization: pozisyon → half (eksen başına 2B), rotasyon → smallest-three (4B).
    /// </summary>
    public sealed class NetWriter
    {
        byte[] _buf;
        int _len;

        public NetWriter(int capacity = 256) { _buf = new byte[Mathf.Max(16, capacity)]; }

        public int Length => _len;

        public void Reset() => _len = 0;

        /// <summary>Yazılan veriyi TAM boyutlu yeni diziye kopyalar (transport'a verilecek paket).</summary>
        public byte[] ToArray()
        {
            var outBuf = new byte[_len];
            System.Buffer.BlockCopy(_buf, 0, outBuf, 0, _len);
            return outBuf;
        }

        void Ensure(int more)
        {
            if (_len + more <= _buf.Length) return;
            int cap = _buf.Length * 2;
            while (cap < _len + more) cap *= 2;
            System.Array.Resize(ref _buf, cap);
        }

        public void Byte(byte v) { Ensure(1); _buf[_len++] = v; }
        public void Bool(bool v) => Byte(v ? (byte)1 : (byte)0);

        public void UShort(ushort v)
        {
            Ensure(2);
            _buf[_len++] = (byte)v;
            _buf[_len++] = (byte)(v >> 8);
        }

        public void Int(int v) => UInt((uint)v);

        public void UInt(uint v)
        {
            Ensure(4);
            _buf[_len++] = (byte)v;
            _buf[_len++] = (byte)(v >> 8);
            _buf[_len++] = (byte)(v >> 16);
            _buf[_len++] = (byte)(v >> 24);
        }

        public void ULong(ulong v)
        {
            Ensure(8);
            for (int i = 0; i < 8; i++) _buf[_len++] = (byte)(v >> (8 * i));
        }

        public void Float(float v)
        {
            // bit-cast (BitConverter.SingleToInt32Bits Unity'de her platformda var)
            UInt((uint)System.BitConverter.SingleToInt32Bits(v));
        }

        /// <summary>Kısa string (UTF8, max 255 byte) — sadece seyrek meta mesajlar için (isim vs.), snapshot'ta KULLANMA.</summary>
        public void ShortString(string s)
        {
            var bytes = string.IsNullOrEmpty(s) ? System.Array.Empty<byte>() : System.Text.Encoding.UTF8.GetBytes(s);
            int n = Mathf.Min(bytes.Length, 255);
            Byte((byte)n);
            Ensure(n);
            System.Buffer.BlockCopy(bytes, 0, _buf, _len, n);
            _len += n;
        }

        /// <summary>Tam hassas Vector3 (12B) — quantize edilmemesi gereken seyrek değerler için.</summary>
        public void Vector3Full(Vector3 v) { Float(v.x); Float(v.y); Float(v.z); }

        /// <summary>Pozisyon quantize: eksen başına half (6B). Hata şehir ölçeğinde (~±250m) ≤ ~6cm — render interp bunu yutar.</summary>
        public void PositionHalf(Vector3 v)
        {
            UShort(Mathf.FloatToHalf(v.x));
            UShort(Mathf.FloatToHalf(v.y));
            UShort(Mathf.FloatToHalf(v.z));
        }

        /// <summary>Rotasyon quantize: smallest-three (4B). En büyük bileşen atılır (2 bit index), kalan üçü 10'ar bit.</summary>
        public void RotationSmallestThree(Quaternion q)
        {
            // normalize + en büyük bileşeni bul
            float ax = Mathf.Abs(q.x), ay = Mathf.Abs(q.y), az = Mathf.Abs(q.z), aw = Mathf.Abs(q.w);
            int big = 0; float bigVal = ax;
            if (ay > bigVal) { big = 1; bigVal = ay; }
            if (az > bigVal) { big = 2; bigVal = az; }
            if (aw > bigVal) { big = 3; bigVal = aw; }

            // en büyük bileşen pozitif olacak şekilde işaretle (q ve -q aynı rotasyon)
            float sign = big switch { 0 => q.x, 1 => q.y, 2 => q.z, _ => q.w } < 0f ? -1f : 1f;

            // kalan üç bileşen [-1/√2, 1/√2] aralığında → 10 bit'e ölçekle
            const float R = 0.70710678f;
            uint packed = (uint)big << 30;
            int shift = 20;
            for (int i = 0; i < 4; i++)
            {
                if (i == big) continue;
                float c = (i switch { 0 => q.x, 1 => q.y, 2 => q.z, _ => q.w }) * sign;
                uint u = (uint)Mathf.RoundToInt((Mathf.Clamp(c, -R, R) / R * 0.5f + 0.5f) * 1023f);
                packed |= (u & 0x3FF) << shift;
                shift -= 10;
            }
            UInt(packed);
        }
    }
}
