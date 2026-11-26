#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DnsServerCore.Blocking;

/// <summary>
/// Domain names that each stand for themselves and every name under them, plus names written <c>*.name</c> that stand
/// only for the names under them. Names are lower case, as <see cref="BlockingNames"/> makes them.
/// </summary>
/// <remarks>
/// A block list can hold a million names, so each is kept as its ASCII bytes in one array rather than as a string of
/// its own: about a third of the memory. The set is filled by one thread and then only read, by any number.
/// </remarks>
internal sealed class DomainSet
{
    private readonly NameTable _names = new();
    private readonly NameTable _subdomainsOnly = new();

    public int Count => _names.Count + _subdomainsOnly.Count;

    /// <returns>False when the set already had the entry.</returns>
    /// <exception cref="ArgumentException">The name isn't ASCII or is longer than 255 characters, which no name
    /// <see cref="BlockingNames"/> makes is.</exception>
    public bool Add(ListLine name) => (name.SubdomainsOnly ? _subdomainsOnly : _names).Add(name.Value);

    /// <summary>Gives back the room kept for names not yet added. A list calls it once it is read.</summary>
    public void TrimExcess()
    {
        _names.TrimExcess();
        _subdomainsOnly.TrimExcess();
    }

    /// <summary>Finds the entry closest to the name that covers it.</summary>
    /// <param name="name">The name asked for, in lower case with no trailing dot.</param>
    /// <param name="entry">The entry as written, with <c>*.</c> in front of one that covers subdomains only.</param>
    public bool TryMatch(ReadOnlySpan<char> name, [NotNullWhen(true)] out string? entry)
    {
        if (_names.TryFindClosest(name, out int length))
        {
            entry = name[^length..].ToString();
            return true;
        }

        if (_subdomainsOnly.Count > 0)
        {
            // A subdomains-only entry doesn't cover its own name, so the search starts one label up.
            int dot = name.IndexOf('.');
            if ((dot >= 0) && _subdomainsOnly.TryFindClosest(name[(dot + 1)..], out length))
            {
                entry = string.Concat("*.", name[^length..]);
                return true;
            }
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// A hash set of ASCII names. Each name is a length byte and its characters in <see cref="_text"/>; each slot
    /// holds a name's hash in its high 32 bits and its offset in the text plus one in its low 32, so 0 is an empty
    /// slot and a probe reads one array. Slots are found by linear probing.
    /// </summary>
    private sealed class NameTable
    {
        private const int MaxLength = 255;
        private const double GrowAt = 0.75;
        private const double TrimTo = 0.7;

        private byte[] _text = [];
        private int _textLength;
        private long[] _slots = [];

        public int Count { get; private set; }

        public bool Add(string name)
        {
            if ((name.Length > MaxLength) || !Ascii.IsValid(name))
                throw new ArgumentException("A blocked name must be ASCII and at most 255 characters.", nameof(name));

            int hash = string.GetHashCode(name.AsSpan());
            if (Contains(name, hash))
                return false;

            if (Count + 1 > _slots.Length * GrowAt)
                Rehash(Math.Max(16, _slots.Length * 2));

            int offset = Append(name);
            Insert(_slots, hash, offset);
            Count++;
            return true;
        }

        public void TrimExcess()
        {
            if (_textLength < _text.Length)
                Array.Resize(ref _text, _textLength);

            int size = (int)Math.Ceiling(Count / TrimTo);
            if (size < _slots.Length)
                Rehash(size);
        }

        /// <summary>Finds the longest stored name that is the name itself or one of its parents.</summary>
        /// <param name="length">How many characters at the end of <paramref name="name"/> the found name is.</param>
        public bool TryFindClosest(ReadOnlySpan<char> name, out int length)
        {
            if (Count > 0)
            {
                ReadOnlySpan<char> candidate = name;
                while (true)
                {
                    if ((candidate.Length <= MaxLength) && Contains(candidate, string.GetHashCode(candidate)))
                    {
                        length = candidate.Length;
                        return true;
                    }

                    int dot = candidate.IndexOf('.');
                    if (dot < 0)
                        break;

                    candidate = candidate[(dot + 1)..];
                }
            }

            length = 0;
            return false;
        }

        private bool Contains(ReadOnlySpan<char> name, int hash)
        {
            if (_slots.Length == 0)
                return false;

            long[] slots = _slots;
            for (int i = SlotOf(hash, slots.Length); ; i = (i + 1 == slots.Length) ? 0 : i + 1)
            {
                long slot = slots[i];
                if (slot == 0)
                    return false;

                if ((int)(slot >> 32) == hash)
                {
                    int offset = (int)slot - 1;
                    int length = _text[offset];
                    if ((length == name.Length) && Ascii.Equals(_text.AsSpan(offset + 1, length), name))
                        return true;
                }
            }
        }

        /// <returns>The name's offset in the text.</returns>
        private int Append(string name)
        {
            int needed = _textLength + 1 + name.Length;
            if (needed > _text.Length)
                Array.Resize(ref _text, Math.Max(Math.Max(256, needed), _text.Length * 2));

            int offset = _textLength;
            _text[offset] = (byte)name.Length;
            _ = Ascii.FromUtf16(name, _text.AsSpan(offset + 1, name.Length), out _);
            _textLength = needed;
            return offset;
        }

        private void Rehash(int size)
        {
            long[] slots = new long[size];
            foreach (long slot in _slots)
            {
                if (slot != 0)
                    Insert(slots, (int)(slot >> 32), (int)slot - 1);
            }

            _slots = slots;
        }

        private static void Insert(long[] slots, int hash, int offset)
        {
            int i = SlotOf(hash, slots.Length);
            while (slots[i] != 0)
                i = (i + 1 == slots.Length) ? 0 : i + 1;

            slots[i] = ((long)hash << 32) | (uint)(offset + 1);
        }

        /// <summary>Maps a hash onto the slots by its high bits, so the table needn't be a power of two.</summary>
        private static int SlotOf(int hash, int size) => (int)(((ulong)(uint)hash * (uint)size) >> 32);
    }
}
