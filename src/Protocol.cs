// What goes over one channel after another, on the receiver's side.
using System;
using System.Collections.Generic;

class Protocol
{
    const long BeatEvery = 10000, DeadAfter = 30000;

    readonly Action<string> applyText;
    readonly object gate = new object();
    long beatSent, heard;       // heard: the last line, or the opening of the channel
    bool answered;

    // tooBig is not called yet: the plugin sends one fixed text only.
    public Protocol(Action<string> applyText, Action tooBig)
    {
        this.applyText = applyText;
    }

    // The plugin has answered a beat on the current channel.
    public bool Answered { get { lock (gate) return answered; } }

    // The first lines on a new channel. These and "beat" are all that is ever written to it.
    public IList<string> Opened(long now)
    {
        lock (gate)
        {
            beatSent = heard = now;
            answered = false;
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

    public void Received(string line, long now)
    {
        lock (gate)
        {
            heard = now;
            if (line == "beat") answered = true;
        }
        // clip, id, seq, total, text: the text is the rest, tabs included.
        string[] f = line.Split(new[] { '\t' }, 5);
        if (f.Length == 5 && f[0] == "clip") applyText(f[4]);
    }

    // The plugin has stopped answering: the channel is to be opened again.
    public bool Dead(long now)
    {
        lock (gate) return now - heard >= DeadAfter;
    }
}
