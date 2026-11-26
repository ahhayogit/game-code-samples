using UnityEngine;

namespace Outposters.Online.Net
{
    /// <summary>
    /// W2a — elle binary okuyucu. Sıra NetWriter ile BİREBİR aynı. Buffer üstünde ilerler, kopyalamaz.
    /// Taşma durumunda exception yerine default döner + <see cref="Overflowed"/> işaretlenir
    /// (bozuk/kötü niyetli paket oyunu düşürmesin — çağıran kontrol eder).
    /// </summary>
    public sealed class NetReader
    {
        byte[] _buf;
        int _pos, _end;

        public bool Overflowed { get; private set; }
        public int Remaining => _end - _pos;

        public void Attach(byte[] buffer, int offset, int length)
        {
            _buf = buffer;
            _pos = offset;
            _end = offset + length;
            Overflowed = false;
        }

        bool Can(int n)
        {
            if (_pos + n <= _end) return true;
            Overflowed = true;
            return false;
        }

        public byte Byte() => Can(1) ? _buf[_pos++] : (byte)0;
        public bool Bool() => Byte() != 0;

        public ushort UShort()
        {
            if (!Can(2)) return 0;
            ushort v = (ushort)(_buf[_pos] | (_buf[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public int Int() => (int)UInt();

        public uint UInt()
        {
            if (!Can(4)) return 0;
            uint v = (uint)(_buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public ulong ULong()
        {
            if (!Can(8)) return 0;
            ulong v = 0;
            for (int i = 0; i < 8; i++) v |= (ulong)_buf[_pos + i] << (8 * i);
            _pos += 8;
            return v;
        }

        public float Float() => System.BitConverter.Int32BitsToSingle((int)UInt());

        public string ShortString()
        {
            int n = Byte();
            if (n == 0 || !Can(n)) return string.Empty;
            string s = System.Text.Encoding.UTF8.GetString(_buf, _pos, n);
            _pos += n;
            return s;
        }

        public Vector3 Vector3Full() => new Vector3(Float(), Float(), Float());

        public Vector3 PositionHalf()
            => new Vector3(Mathf.HalfToFloat(UShort()), Mathf.HalfToFloat(UShort()), Mathf.HalfToFloat(UShort()));

        public Quaternion RotationSmallestThree()
        {
            uint packed = UInt();
            int big = (int)(packed >> 30);
            const float R = 0.70710678f;

            float a = (((packed >> 20) & 0x3FF) / 1023f - 0.5f) * 2f * R;
            float b = (((packed >> 10) & 0x3FF) / 1023f - 0.5f) * 2f * R;
            float c = ((packed & 0x3FF) / 1023f - 0.5f) * 2f * R;
            float d = Mathf.Sqrt(Mathf.Max(0f, 1f - a * a - b * b - c * c)); // en büyük bileşen (pozitif)

            return big switch
            {
                0 => new Quaternion(d, a, b, c),
                1 => new Quaternion(a, d, b, c),
                2 => new Quaternion(a, b, d, c),
                _ => new Quaternion(a, b, c, d),
            };
        }
    }
}
