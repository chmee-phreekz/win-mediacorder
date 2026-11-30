using MediaRecorder.Core.Editing;

namespace MediaRecorder.Core.Tests;

public class MarkerTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void Add_SortsByTimeAndCyclesColors()
    {
        var list = new MarkerList();
        var b = list.Add(S(5), out _);
        var a = list.Add(S(2), out _);
        Assert.Equal([a.Id, b.Id], list.All.Select(m => m.Id));
        Assert.NotEqual(a.ColorIndex, b.ColorIndex);
    }

    [Fact]
    public void Add_SameSpot_ReturnsExisting()
    {
        var list = new MarkerList();
        var first = list.Add(S(3), out bool added1);
        var second = list.Add(S(3.002), out bool added2);
        Assert.True(added1);
        Assert.False(added2);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, list.Count);
    }

    [Fact]
    public void Add_AdjacentFramesAt60fps_AreSeparateMarkers()
    {
        var list = new MarkerList();
        var f1 = Timecode.SnapToFrame(S(2), 60);
        var f2 = Timecode.SnapToFrame(S(2 + 1 / 60.0), 60);
        list.Add(f1, out bool a1);
        list.Add(f2, out bool a2);
        Assert.True(a1);
        Assert.True(a2);
        Assert.Equal([f1, f2], list.All.Select(m => m.Time));
    }

    [Fact]
    public void Remove_And_SetColor_RaiseChanged()
    {
        var list = new MarkerList();
        int changes = 0;
        list.Changed += (_, _) => changes++;
        var m = list.Add(S(1), out _);
        Assert.True(list.SetColor(m.Id, 4));
        Assert.Equal(4, list.Find(m.Id)!.ColorIndex);
        Assert.True(list.Remove(m.Id));
        Assert.False(list.Remove(m.Id));
        Assert.Equal(3, changes);
    }

    [Fact]
    public void NextAndPrevious_SkipMarkerAtPlayhead()
    {
        var list = new MarkerList();
        list.Add(S(1), out _);
        list.Add(S(4), out _);
        list.Add(S(9), out _);
        Assert.Equal(S(9), list.Next(S(4))!.Time);
        Assert.Equal(S(1), list.Previous(S(4))!.Time);
        Assert.Null(list.Next(S(9)));
        Assert.Null(list.Previous(S(1)));
    }

    [Fact]
    public void CutRange_RemovesInsideAndShiftsLater()
    {
        var list = new MarkerList();
        list.Add(S(1), out _);
        list.Add(S(3), out _);
        list.Add(S(8), out _);
        list.CutRange(S(2), S(5));
        Assert.Equal([S(1), S(5)], list.All.Select(m => m.Time));
    }
}
