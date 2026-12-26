using System.IO;
using System.Text;

namespace TacticalDisplay.App.Data;

/// <summary>Joins a CommBus message that SimConnect delivered in parts. A message with a missing or repeated part is dropped.</summary>
internal sealed class CommBusMessageAssembler
{
    private readonly MemoryStream _bytes = new();
    private uint _parts;
    private uint _nextPart;

    public void Clear()
    {
        _bytes.SetLength(0);
        _parts = 0;
        _nextPart = 0;
    }

    /// <summary>Returns the message once its last part has arrived.</summary>
    public string? Add(uint partIndex, uint parts, ReadOnlySpan<byte> bytes)
    {
        if (partIndex == 0)
        {
            Clear();
            _parts = parts;
        }
        if (parts != _parts || partIndex != _nextPart)
        {
            Clear();
            return null;
        }
        // Decoded only when complete, because a part may end in the middle of a character.
        _bytes.Write(bytes);
        _nextPart++;
        if (_nextPart != _parts) return null;
        var message = Encoding.UTF8.GetString(_bytes.GetBuffer(), 0, (int)_bytes.Length).TrimEnd('\0');
        Clear();
        return message;
    }
}
