using System;
using System.Collections.Generic;

namespace BoneJoursTale
{
    /// <summary>Receives events of type <typeparamref name="T"/> from a <see cref="Channel{T}"/>.</summary>
    public interface IEventHandler<T> where T : struct
    {
        void Handle(in T e);
    }

    /// <summary>Lets the bus flush a channel's queued events without knowing their type.</summary>
    internal interface IQueuedChannel
    {
        void Flush();
    }

    /// <summary>
    /// One event type's subscribers. <see cref="Publish"/> delivers at once, in subscription order;
    /// <see cref="Enqueue"/> holds the event until the bus flushes (end of frame). Handlers may subscribe or
    /// unsubscribe while an event is being delivered. No allocations once the lists have grown.
    /// </summary>
    public sealed class Channel<T> : IQueuedChannel where T : struct
    {
        private IEventHandler<T>[] _handlers = new IEventHandler<T>[4];
        private int _count;
        private int _publishing;
        private bool _hasGaps;
        private T[] _queue = new T[4];
        private int _queued;
        private readonly EventBus _bus;

        internal Channel(EventBus bus) => _bus = bus;

        public void Subscribe(IEventHandler<T> handler)
        {
            if (handler == null) return;
            for (int i = 0; i < _count; i++)
            {
                if (ReferenceEquals(_handlers[i], handler)) return;
            }
            if (_count == _handlers.Length) Array.Resize(ref _handlers, _count * 2);
            _handlers[_count++] = handler;
        }

        public void Unsubscribe(IEventHandler<T> handler)
        {
            for (int i = 0; i < _count; i++)
            {
                if (!ReferenceEquals(_handlers[i], handler)) continue;
                if (_publishing > 0)
                {
                    // Mid-delivery: leave a gap so the loop's indices stay valid; close it afterwards.
                    _handlers[i] = null;
                    _hasGaps = true;
                }
                else
                {
                    Array.Copy(_handlers, i + 1, _handlers, i, _count - i - 1);
                    _handlers[--_count] = null;
                }
                return;
            }
        }

        public void Publish(in T e)
        {
            _publishing++;
            int count = _count; // handlers added during delivery hear the next event, not this one
            try
            {
                for (int i = 0; i < count; i++)
                {
                    IEventHandler<T> handler = _handlers[i];
                    if (handler == null) continue;
                    try
                    {
                        handler.Handle(e);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(LogCategory.General, $"{typeof(T).Name} handler {handler.GetType().Name} threw: {ex}");
                    }
                }
            }
            finally
            {
                if (--_publishing == 0 && _hasGaps) Compact();
            }
        }

        /// <summary>Delivers <paramref name="e"/> when the bus flushes, at the end of this frame.</summary>
        public void Enqueue(in T e)
        {
            if (_queued == _queue.Length) Array.Resize(ref _queue, _queued * 2);
            if (_queued == 0) _bus.MarkQueued(this);
            _queue[_queued++] = e;
        }

        void IQueuedChannel.Flush()
        {
            // Events queued while flushing wait for the next flush.
            int count = _queued;
            _queued = 0;
            for (int i = 0; i < count; i++)
            {
                T e = _queue[i];
                _queue[i] = default;
                Publish(e);
            }
        }

        private void Compact()
        {
            int write = 0;
            for (int read = 0; read < _count; read++)
            {
                if (_handlers[read] != null) _handlers[write++] = _handlers[read];
            }
            for (int i = write; i < _count; i++) _handlers[i] = null;
            _count = write;
            _hasGaps = false;
        }
    }

    /// <summary>
    /// The game's events, one <see cref="Channel{T}"/> per event struct. Injected (one per lifetime scope), never
    /// static, so a scene and its tests each get their own. Delivery is synchronous by default; queued events are
    /// delivered by <see cref="FlushQueued"/>, which the scope's pump calls once a frame.
    /// </summary>
    public sealed class EventBus
    {
        private readonly Dictionary<Type, object> _channels = new Dictionary<Type, object>(32);
        private readonly List<IQueuedChannel> _pending = new List<IQueuedChannel>(8);
        private readonly List<IQueuedChannel> _flushing = new List<IQueuedChannel>(8);

        public Channel<T> Get<T>() where T : struct
        {
            if (_channels.TryGetValue(typeof(T), out object channel)) return (Channel<T>)channel;
            var created = new Channel<T>(this);
            _channels.Add(typeof(T), created);
            return created;
        }

        public void Publish<T>(in T e) where T : struct => Get<T>().Publish(e);

        public void Enqueue<T>(in T e) where T : struct => Get<T>().Enqueue(e);

        public void Subscribe<T>(IEventHandler<T> handler) where T : struct => Get<T>().Subscribe(handler);

        public void Unsubscribe<T>(IEventHandler<T> handler) where T : struct => Get<T>().Unsubscribe(handler);

        internal void MarkQueued(IQueuedChannel channel) => _pending.Add(channel);

        public void FlushQueued()
        {
            if (_pending.Count == 0) return;
            _flushing.AddRange(_pending);
            _pending.Clear();
            foreach (IQueuedChannel channel in _flushing) channel.Flush();
            _flushing.Clear();
        }
    }
}
