using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

static partial class Tests
{
    static string Joined(IList<string> lines)
    {
        var r = new Reassembler();
        string whole = null;
        foreach (string line in lines) whole = r.Add(line);
        return whole;
    }

    static void ClipTests()
    {
        foreach (string s in new[] { "plain", "a\tb\t\tc", "1\r\n2\n3\r\n", "\u0436\u20ac",
            new string('x', 3500), new string('x', 3501),
            new string('x', 3497) + "\uD83D\uDE00",         // the pair lies across the border
            new string('\u20ac', 4000),
            new string('\u0436', 5000),                     // Cyrillic
            string.Concat(Enumerable.Repeat("\uD83D\uDE00", 3000)) })
        {
            IList<string> lines = ClipFrame.Chunks(7, s);
            Check("clip: the same text comes out, length " + s.Length, Joined(lines) == s);
            Check("clip: chunks within the limit, length " + s.Length, lines.All(l =>
            {
                int id, seq, total; string payload;
                return ClipFrame.TryParse(l, out id, out seq, out total, out payload)
                    && id == 7 && total == lines.Count && Encoding.UTF8.GetByteCount(payload) <= 3500;
            }));
        }
        Check("clip: 3500 bytes are one chunk, 3501 are two",
            ClipFrame.Chunks(1, new string('x', 3500)).Count == 1 && ClipFrame.Chunks(1, new string('x', 3501)).Count == 2);
        Check("clip: the limit itself is sent, one more is not",
            ClipFrame.Chunks(1, new string('x', 1000000)) != null && ClipFrame.Chunks(1, new string('x', 1000001)) == null);
        Check("clip: the limit counts bytes, not characters",
            ClipFrame.Chunks(1, new string('\u20ac', 333334)) == null);
        // Joining the strings would mend a split pair, the channel's UTF-8 would not.
        Check("clip: a surrogate pair is not split",
            ClipFrame.Chunks(1, new string('x', 3497) + "\uD83D\uDE00")
                .All(l => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(l)) == l));

        int a, b, c; string p;
        foreach (string bad in new[] { "", "beat", "clip", "clip\t1\t1\t1", "clip\tx\t1\t1\ttext", "clip\t1\t2\t1\ttext", "clip\t1\t0\t1\ttext" })
            Check("clip: not a chunk: " + bad.Replace('\t', ' '), !ClipFrame.TryParse(bad, out a, out b, out c, out p));

        IList<string> three = ClipFrame.Chunks(1, new string('y', 8000)), other = ClipFrame.Chunks(1, new string('z', 8000));
        var r = new Reassembler();
        r.Add(three[0]);
        Check("clip: a new copy replaces an unfinished one, even with the same id",
            r.Add(other[0]) == null && r.Add(other[1]) == null && r.Add(other[2]) == new string('z', 8000));
        r.Add(three[0]);
        Check("clip: a gap drops the copy", r.Add(three[2]) == null && r.Add(three[1]) == null && r.Add(three[2]) == null);
        r.Add(three[0]);
        Check("clip: a chunk with another id drops the copy",
            r.Add(ClipFrame.Chunks(2, new string('y', 8000))[1]) == null && r.Add(three[1]) == null && r.Add(three[2]) == null);
        r.Add(three[0]);
        Check("clip: a chunk with another total drops the copy",
            r.Add("clip\t1\t2\t4\ty") == null && r.Add(three[1]) == null && r.Add(three[2]) == null);
        r.Add(three[0]); r.Add(three[1]); r.Reset();
        Check("clip: nothing is left after a reset", r.Add(three[2]) == null);

        var s1 = new ClipSender();
        Check("send: no text, empty text", s1.Plan(null, 0).Count == 0 && s1.Plan("", 0).Count == 0);
        Check("send: a text", s1.Plan("A", 0).Single() == "clip\t1\t1\t1\tA");
        Check("send: the same text within 2 s is skipped", s1.Plan("A", 1999).Count == 0);
        Check("send: and sent again after that", s1.Plan("A", 2000).Single() == "clip\t2\t1\t1\tA");
        Check("send: another text at once", s1.Plan("B", 2001).Count == 1 && s1.Plan("A", 2002).Count == 1);
        s1.Forget();
        Check("send: a repeat after Forget", s1.Plan("A", 2003).Count == 1);
        Check("send: too big", s1.Plan(new string('x', 1000001), 5000).Single() == "toobig");
    }
}
