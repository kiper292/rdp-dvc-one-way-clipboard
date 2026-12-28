// The text of one copy as lines of the channel, and the choice of what to send.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// A chunk is "clip\t<id>\t<seq>\t<total>\t<text>", seq from 1.
static class ClipFrame
{
    public const int MaxPayloadBytes = 3500, MaxTotalBytes = 1000000;

    // Null if the text is too big to be sent.
    public static IList<string> Chunks(int id, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxTotalBytes) return null;

        var parts = new List<string>();
        int start = 0, bytes = 0, i = 0;
        while (i < text.Length)
        {
            // A surrogate pair is one character and goes into one chunk.
            int length = char.IsSurrogatePair(text, i) ? 2 : 1;
            int c = text[i];
            int size = length == 2 ? 4 : c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
            if (bytes + size > MaxPayloadBytes)
            {
                parts.Add(text.Substring(start, i - start));
                start = i;
                bytes = 0;
            }
            bytes += size;
            i += length;
        }
        parts.Add(text.Substring(start));

        var lines = new List<string>();
        for (int n = 0; n < parts.Count; n++)
            lines.Add("clip\t" + id + "\t" + (n + 1) + "\t" + parts.Count + "\t" + parts[n]);
        return lines;
    }

    // The payload is the rest of the line, tabs included.
    public static bool TryParse(string line, out int id, out int seq, out int total, out string payload)
    {
        id = seq = total = 0;
        payload = null;
        string[] f = line.Split(new[] { '\t' }, 5);
        if (f.Length != 5 || f[0] != "clip" || !Number(f[1], out id) || !Number(f[2], out seq) || !Number(f[3], out total))
            return false;
        if (seq < 1 || seq > total) return false;
        payload = f[4];
        return true;
    }

    // Digits only.
    static bool Number(string s, out int value)
    {
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

// Puts the chunks of a copy together again. The channel keeps their order.
class Reassembler
{
    readonly StringBuilder text = new StringBuilder();
    int id, total, next;    // next: the seq that goes on with the current copy, 0 if there is none

    // The whole text with the last chunk, else null.
    public string Add(string line)
    {
        int lineId, seq, lineTotal;
        string payload;
        if (!ClipFrame.TryParse(line, out lineId, out seq, out lineTotal, out payload)) return null;

        if (seq == 1)
        {
            Reset();
            id = lineId;
            total = lineTotal;
        }
        else if (seq != next || lineId != id || lineTotal != total)
        {
            Reset();
            return null;
        }
        text.Append(payload);
        next = seq + 1;
        if (seq < total) return null;

        string whole = text.ToString();
        Reset();
        return whole;
    }

    public void Reset()
    {
        text.Length = 0;
        next = 0;
    }
}

// Decides what goes over the channel for a text that was copied. Safe to call from any thread.
class ClipSender
{
    const long RepeatWithin = 2000;

    readonly object gate = new object();
    string last;        // the last text planned, null after Forget
    long lastAt;
    int id;

    // The lines to send: none, the chunks of the text, or "toobig".
    public IList<string> Plan(string text, long now)
    {
        lock (gate)
        {
            // One copy can be reported more than once.
            if (string.IsNullOrEmpty(text) || (text == last && now - lastAt < RepeatWithin)) return new List<string>();
            last = text;
            lastAt = now;
            IList<string> lines = ClipFrame.Chunks(id + 1, text);
            if (lines == null) return new List<string> { "toobig" };
            id++;
            return lines;
        }
    }

    // The next text is sent even if it is a repeat.
    public void Forget()
    {
        lock (gate) last = null;
    }
}
