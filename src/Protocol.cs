// What goes over one channel after another, on the receiver's side.
using System;
using System.Collections.Generic;

class Protocol
{
    const long BeatEvery = 10000, DeadAfter = 30000;

    readonly Action<string> applyText;
    readonly Action tooBig;
    readonly object gate = new object();
    readonly Reassembler copy = new Reassembler();
    long beatSent, heard;       // heard: the last line, or the opening of the channel
    bool answered;

    public Protocol(Action<string> applyText, Action tooBig)
    {
        this.applyText = applyText;
        this.tooBig = tooBig;
    }

    // The plugin has sent something on the current channel.
    public bool Answered { get { lock (gate) return answered; } }

    // The first lines on a new channel. These and "beat" are all that is ever written to it.
    public IList<string> Opened(long now)
    {
        lock (gate)
        {
            beatSent = heard = now;
            answered = false;
            copy.Reset();       // the rest of an unfinished copy will not come
        }
        return new List<string> { "hello\t1", "beat" };
    }

    public IList<string> Tick(long now)
    {
        var lines = new List<string>();
        lock (gate)
        {
            if (now - beatSent >= BeatEvery)
            {
                beatSent = now;
                lines.Add("beat");
            }
        }
        return lines;
    }

    // "beat", a chunk of a copy or "toobig".
    public void Received(string line, long now)
    {
        string text;
        lock (gate)
        {
            heard = now;
            answered = true;
            text = copy.Add(line);
        }
        // Outside the lock: the callbacks may take their time or ask for our state.
        if (text != null) applyText(text);
        else if (line == "toobig") tooBig();
    }

    // The plugin has stopped answering: the channel is to be opened again.
    public bool Dead(long now)
    {
        lock (gate) return now - heard >= DeadAfter;
    }
}
