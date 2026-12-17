using System;
using System.Collections.Concurrent;
using UnityEngine.Pool;

namespace LiveKit.Internal.FFI.Pools
{
    public class ThreadSafeObjectPool<T> : IObjectPool<T> where T : class
    {
        private readonly Func<T> create;
        private readonly Action<T>? actionOnRelease;
        private readonly ConcurrentQueue<T> queue = new();

        public ThreadSafeObjectPool(Func<T> create, Action<T>? actionOnRelease = null)
        {
            this.create = create;
            this.actionOnRelease = actionOnRelease;
        }

        public T Get()
        {
            return queue.TryDequeue(out var result) 
                ? result!
                : create()!;
        }

        public PooledObject<T> Get(out T v)
        {
            v = Get();
            return new PooledObject<T>();
        }

        public void Release(T element)
        {
            actionOnRelease?.Invoke(element);
            queue.Enqueue(element);
        }

        public void Clear()
        {
            queue.Clear();
        }

        public int CountInactive => queue.Count;
    }
}