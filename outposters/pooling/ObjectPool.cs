using System;
using System.Collections.Generic;

namespace Outposters.Pooling
{
    /// <summary>
    /// Generic, alokasyonsuz nesne havuzu (saf C#). Gameplay sırasında "new" YOK — al/ver.
    /// Unity GameObject'ler için <see cref="GameObjectPool"/> kullan; bu sınıf saf veri/sınıf nesneleri içindir.
    /// </summary>
    public sealed class ObjectPool<T> where T : class
    {
        readonly Func<T> _factory;
        readonly Action<T> _onGet;
        readonly Action<T> _onRelease;
        readonly Stack<T> _free;

        public int CountInactive => _free.Count;
        public int CountActive { get; private set; }

        public ObjectPool(Func<T> factory, Action<T> onGet = null, Action<T> onRelease = null, int prewarm = 0)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _onGet = onGet;
            _onRelease = onRelease;
            _free = new Stack<T>(prewarm > 0 ? prewarm : 16);
            for (int i = 0; i < prewarm; i++) _free.Push(_factory());
        }

        public T Get()
        {
            T item = _free.Count > 0 ? _free.Pop() : _factory();
            CountActive++;
            _onGet?.Invoke(item);
            return item;
        }

        public void Release(T item)
        {
            _onRelease?.Invoke(item);
            _free.Push(item);
            if (CountActive > 0) CountActive--;
        }
    }
}
