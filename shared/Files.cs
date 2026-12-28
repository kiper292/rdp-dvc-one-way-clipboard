// The messages of the file channel that the plugin sends: a byte 'L' and a line, or 'D' and file data.
using System;
using System.Text;

static class FileFrame
{
    public const string ChannelName = "rdp-clip-file";
    public const int BlockBytes = 32768, WindowBytes = 1048576, AckBytes = 131072;

    public static byte[] Line(string line)
    {
        byte[] message = new byte[1 + Encoding.UTF8.GetByteCount(line)];
        message[0] = (byte)'L';
        Encoding.UTF8.GetBytes(line, 0, line.Length, message, 1);
        return message;
    }

    // The first count bytes of the block.
    public static byte[] Data(byte[] block, int count)
    {
        byte[] message = new byte[1 + count];
        message[0] = (byte)'D';
        Buffer.BlockCopy(block, 0, message, 1, count);
        return message;
    }

    public static bool IsData(byte[] message)
    {
        return message.Length > 0 && message[0] == 'D';
    }

    // Null if it is not a line.
    public static string Text(byte[] message)
    {
        return message.Length > 0 && message[0] == 'L' ? Encoding.UTF8.GetString(message, 1, message.Length - 1) : null;
    }
}
