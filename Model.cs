namespace WinTile;

public enum Dir { Left, Right, Up, Down }

public sealed class Win
{
    public IntPtr Hwnd;
    public long Seq;             // order windows appeared in (1st, 2nd window of an app)
    public string Class = "", Process = "";
    public Workspace Ws = null!;
    public Node? Leaf;           // null when floating
    public bool Floating;
    public bool WasTopmost;      // always-on-top by itself before we managed it: never touched
    public bool PinnedTop;       // we put it in the always-on-top layer (floats on the visible workspace)
    public bool Game;            // fullscreen game: never moved/resized, sent to the back when hidden
    public long HiddenAt;        // games: when it was sent to the back (Environment.TickCount64)
    public long RestoreUntil;    // games: we just asked it to un-minimize; treat it as on screen until then
    public bool ForcedGame;      // listed in gameProcesses
    public bool Tiled => !Floating && !Game;
    public bool Hidden;          // parked offscreen because its workspace is not shown
    public long QuietUntil;      // just reopened at sign-in: taking focus by itself isn't the user asking for it
    public bool TabRemoved;      // we removed its taskbar button
    public RECT FloatRect;       // window rect (incl. invisible borders) while floating
    public RECT LastTarget;
    public bool HasTarget;
    public int Fight;            // how many times we corrected an app that moved itself
    public RECT LastVisual;      // visible frame we last asked for
    public bool HasVisual;
    public int MinW, MinH;       // learned minimum frame size (app refused to get smaller)
    public override string ToString() => $"{Process}/{Class} {Hwnd}";
}

/// <summary>Dwindle binary tree node. Leaf when Win != null.</summary>
public sealed class Node
{
    public Node? Parent, A, B;
    public Win? Win;
    public bool SideBySide;      // true: A | B, false: A over B
    public double Ratio = 0.5;
    public RECT Rect;            // full slot (before inner gaps)
    public bool IsLeaf => Win != null;

    public IEnumerable<Node> Leaves()
    {
        if (IsLeaf) { yield return this; yield break; }
        foreach (var n in A!.Leaves()) yield return n;
        foreach (var n in B!.Leaves()) yield return n;
    }

    public IEnumerable<Node> All()
    {
        yield return this;
        if (IsLeaf) yield break;
        foreach (var n in A!.All()) yield return n;
        foreach (var n in B!.All()) yield return n;
    }
}

public sealed class Workspace
{
    public int Id;
    public Display? Mon;          // monitor this workspace lives on
    public Node? Root;
    public readonly List<Win> Windows = new(); // most-recently-focused first
    public Win? Focused;
    public Win? Fullscreen;
    public bool Visible => Mon != null && Mon.Active == this;
    public override string ToString() => $"ws{Id}";
}

public sealed class Display
{
    public IntPtr Handle;
    public string Device = "";
    public RECT Bounds, Work;
    public double Scale = 1;
    public Workspace Active = null!;
}
