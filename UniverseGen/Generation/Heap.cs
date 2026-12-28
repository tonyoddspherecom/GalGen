namespace UniverseGen.Generation;

/// Cells by height, lowest first; at the same height, by number, so that the answer is always the same.
internal sealed class Heap(int capacity)
{
    private ulong[] _items = new ulong[capacity];
    public int Count { get; private set; }
    public void Clear() => Count = 0;

    public void Push(float height, int cell)
    {
        if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
        // A float's bits sort as it does, once the negative ones are turned over.
        int bits = BitConverter.SingleToInt32Bits(height);
        uint key = bits < 0 ? ~(uint)bits : (uint)bits | 0x80000000u;
        ulong item = (ulong)key << 32 | (uint)cell;
        int at = Count++;
        while (at > 0)
        {
            int parent = (at - 1) >> 2;
            if (_items[parent] <= item) break;
            _items[at] = _items[parent];
            at = parent;
        }
        _items[at] = item;
    }

    public int Pop()
    {
        ulong top = _items[0], item = _items[--Count];
        int at = 0;
        while (true)
        {
            int child = at * 4 + 1;
            if (child >= Count) break;
            int least = child, end = Math.Min(child + 4, Count);
            for (int c = child + 1; c < end; c++) if (_items[c] < _items[least]) least = c;
            if (_items[least] >= item) break;
            _items[at] = _items[least];
            at = least;
        }
        _items[at] = item;
        return (int)(uint)top;
    }
}
