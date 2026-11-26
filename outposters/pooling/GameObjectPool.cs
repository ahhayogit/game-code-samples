using System.Collections.Generic;
using UnityEngine;

namespace Outposters.Pooling
{
    /// <summary>
    /// Prefab tabanlı GameObject havuzu. Instantiate SADECE prewarm'da (veya zorunlu genişlemede) olur;
    /// gameplay'de Get/Release = SetActive aç/kapa. GC spike / hitch yok.
    /// 150 düşman + sürekli mermi + VFX + ragdoll için zorunlu omurga.
    /// </summary>
    public sealed class GameObjectPool
    {
        readonly GameObject _prefab;
        readonly Transform _parent;
        readonly Stack<GameObject> _free = new Stack<GameObject>();
        readonly bool _allowExpand;
        int _expandCount;   // (2026-10-07) çalışma anı genişleme adedi — uyarı havuz başına BİR KEZ, gerisi sayılır

        /// <summary>Prewarm yetmediği için çalışma anında yapılan Instantiate adedi (teşhis/eval).</summary>
        public int ExpandCount => _expandCount;

        public GameObjectPool(GameObject prefab, Transform parent = null, int prewarm = 0, bool allowExpand = true)
        {
            _prefab = prefab;
            _parent = parent;
            _allowExpand = allowExpand;
            for (int i = 0; i < prewarm; i++)
            {
                var go = CreateNew();
                go.SetActive(false);
                _free.Push(go);
            }
        }

        GameObject CreateNew() => Object.Instantiate(_prefab, _parent);

        public GameObject Get(Vector3 position, Quaternion rotation)
        {
            GameObject go;
            if (_free.Count > 0)
            {
                go = _free.Pop();
            }
            else if (_allowExpand)
            {
                // Prewarm yetmedi: çalışma anında büyüt ama uyar — wave warmup sayısı artırılmalı.
                // (2026-10-07 log hijyeni) Uyarı havuz başına BİR KEZ (eskiden her genişlemede: Player.log spam'i);
                // sonrakiler sayılır, 2'nin kuvvetlerinde perf loguna olay satırı düşer (adet büyümesi görünsün).
                _expandCount++;
                if (_expandCount == 1)
                    Debug.LogWarning($"[Pool] '{_prefab.name}' havuzu tükendi, genişletiliyor. Prewarm sayısını artır. " +
                                     "(sonraki genişlemeler bu havuz için tekrar uyarılmaz; adet: ExpandCount / perf logu O satırı)");
                else if ((_expandCount & (_expandCount - 1)) == 0)
                    Outposters.Diagnostics.PerfLog.Olay("havuz genisledi: " + _prefab.name + " x" + _expandCount);
                go = CreateNew();
            }
            else
            {
                return null;
            }

            go.transform.SetPositionAndRotation(position, rotation);
            go.SetActive(true);
            if (go.TryGetComponent<IPoolable>(out var p)) p.OnSpawned();
            return go;
        }

        public void Release(GameObject go)
        {
            if (go.TryGetComponent<IPoolable>(out var p)) p.OnDespawned();
            go.SetActive(false);
            _free.Push(go);
        }
    }
}
