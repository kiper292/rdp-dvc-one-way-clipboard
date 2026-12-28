using System;
using System.Collections.Generic;
using System.Linq;

static partial class Tests
{
    static void ProtocolTests()
    {
        var applied = new List<string>();
        int big = 0;
        var p = new Protocol(applied.Add, () => big++);
        Check("protocol: the first lines", p.Opened(0).SequenceEqual(new[] { "hello\t1", "beat" }) && !p.Answered);
        Check("protocol: a beat every 10 s", p.Tick(9999).Count == 0 && p.Tick(10000).Single() == "beat" && p.Tick(10001).Count == 0);
        p.Received("beat", 10100);
        Check("protocol: answered", p.Answered);

        IList<string> chunks = ClipFrame.Chunks(1, new string('a', 8000));
        p.Received(chunks[0], 20000);
        p.Received("beat", 25000);      // the copy goes on past it
        p.Received(chunks[1], 30000);
        Check("protocol: nothing is applied before the last chunk", applied.Count == 0);
        Check("protocol: chunks are a sign of life", !p.Dead(59999) && p.Dead(60000));
        p.Received(chunks[2], 30001);
        Check("protocol: a whole copy is applied once", applied.Count == 1 && applied[0] == new string('a', 8000));

        p.Received("toobig", 30002);
        Check("protocol: too big", big == 1 && applied.Count == 1);
        p.Received("something new", 30003);
        Check("protocol: unknown lines are ignored", big == 1 && applied.Count == 1);

        p.Received(chunks[0], 30004);
        p.Received(chunks[1], 30005);
        p.Opened(40000);
        Check("protocol: a new channel has not answered yet", !p.Answered);
        p.Received(chunks[2], 40001);
        Check("protocol: a new channel forgets an unfinished copy", applied.Count == 1);
        Check("protocol: any line is an answer", p.Answered);
        foreach (string line in chunks) p.Received(line, 40002);
        Check("protocol: the same copy again arrives whole", applied.Count == 2 && applied[1] == new string('a', 8000));
    }
}
