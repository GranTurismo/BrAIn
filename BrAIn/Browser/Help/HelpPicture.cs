namespace BrAIn.Browser.Help;

/// <summary>The picture of the page a helper gets: 4 bytes a pixel (blue, green, red, unused), rows top to bottom.</summary>
internal sealed record HelpPicture(byte[] Px, int W, int H)
{
    internal readonly record struct Box(int X, int Y, int W, int H);

    /// <summary>The largest picture sent, in pixels across: enough to read small text, small enough for a home connection.</summary>
    public const int MaxWidth = 1600, MaxHeight = 2400;
    private const int Tile = 64;

    /// <summary>Paints over what the helper must not see. This happens here, before anything is compared, compressed or sent.</summary>
    public void Cover(IEnumerable<Box> boxes)
    {
        foreach (var b in boxes)
        {
            int x0 = Math.Clamp(b.X, 0, W), x1 = Math.Clamp(b.X + b.W, 0, W), y0 = Math.Clamp(b.Y, 0, H), y1 = Math.Clamp(b.Y + b.H, 0, H);
            for (var y = y0; y < y1; y++)
            {
                var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Px.AsSpan((y * W + x0) * 4, Math.Max(0, x1 - x0) * 4));
                row.Fill(0xFF2E2A27);
            }
        }
    }

    /// <summary>The parts that differ from <paramref name="before"/>, as few rectangles as a simple merge gives; everything when there
    /// is nothing to compare with or most of it changed.</summary>
    public List<Box> Changed(HelpPicture? before)
    {
        if (before is null || before.W != W || before.H != H) return [new(0, 0, W, H)];
        int cols = (W + Tile - 1) / Tile, rows = (H + Tile - 1) / Tile, dirty = 0;
        var done = new List<Box>();
        var open = new List<Box>(); // rectangles that reach the row above: the same run again makes them taller
        for (var r = 0; r < rows; r++)
        {
            int y = r * Tile, h = Math.Min(Tile, H - y);
            var runs = new List<Box>();
            for (var c = 0; c < cols; c++)
            {
                int x = c * Tile, w = Math.Min(Tile, W - x);
                if (Same(before.Px, x, y, w, h)) continue;
                dirty++;
                if (runs.Count > 0 && runs[^1].X + runs[^1].W == x) runs[^1] = runs[^1] with { W = runs[^1].W + w };
                else runs.Add(new(x, y, w, h));
            }
            var next = new List<Box>();
            foreach (var run in runs)
            {
                var i = open.FindIndex(o => o.X == run.X && o.W == run.W);
                if (i < 0) { next.Add(run); continue; }
                next.Add(open[i] with { H = open[i].H + run.H });
                open.RemoveAt(i);
            }
            done.AddRange(open);
            open = next;
        }
        done.AddRange(open);
        return dirty > cols * rows * 0.6 ? [new(0, 0, W, H)] : done;
    }

    private bool Same(byte[] other, int x, int y, int w, int h)
    {
        for (var i = 0; i < h; i++)
        {
            var at = ((y + i) * W + x) * 4;
            if (!Px.AsSpan(at, w * 4).SequenceEqual(other.AsSpan(at, w * 4))) return false;
        }
        return true;
    }

    /// <summary>One part on its own, rows without gaps. The systems' image code gets this and never a view into the whole picture: macOS
    /// copies complete rows, so for a part at the bottom that doesn't start at the left edge it read past the end of the picture.</summary>
    public byte[] Cut(Box b)
    {
        if (b.X < 0 || b.Y < 0 || b.W < 1 || b.H < 1 || b.X + b.W > W || b.Y + b.H > H) throw new ArgumentOutOfRangeException(nameof(b));
        if (b.W == W && b.H == H) return Px;
        var px = new byte[b.W * b.H * 4];
        for (var y = 0; y < b.H; y++) Buffer.BlockCopy(Px, ((b.Y + y) * W + b.X) * 4, px, y * b.W * 4, b.W * 4);
        return px;
    }

    /// <summary>The size to send a view of this many device pixels at.</summary>
    public static (int W, int H) Fit(double w, double h)
    {
        var k = Math.Min(1, Math.Min(MaxWidth / w, MaxHeight / h));
        return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
    }
}
