using OotModStudio.Scene;
using OotModStudio.Schedule;

namespace OotModStudio.Gui.Schedule;

/// The "Mapping" view of the sheet: the day of the row picked on the timeline, as a route on the area's map. The
/// timeline stays under it: a step picked there is the gold mark, a mark clicked here is the step picked there.
public sealed partial class SchedulePanel
{
    internal const int MapView = 2;

    readonly RouteMap _routeMap = new();
    readonly ComboBox _mapPlace = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, AccessibleName = "Place", FormattingEnabled = true };
    readonly Button _mapWhole = new() { Text = "Whole route", AutoSize = true };
    readonly Button _mapAdd = new() { Text = "Add stop", AutoSize = true };
    WalkGround? _ground;    // where the shown area can be walked on
    ActionRow? _mapRow;
    AreaMap? _mapAsked;     // the map whose picture is shown or being read
    string? _mapPicked;     // the place chosen in the list (its key), until another character is shown
    string? _mapOf;
    bool _fillingMap;

    sealed record MapPlace(DayPlace Place, string Words) { public override string ToString() => Words; }

    Panel BuildMapView()
    {
        var page = new Panel { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(10, 2, 10, 4) };
        _mapRow = new ActionRow(new Label { Text = "Placed at", AutoSize = true, Padding = new Padding(0, 7, 4, 0), UseMnemonic = false }, _mapPlace, _mapWhole, _mapAdd) { Folds = true, Tips = _tips, Padding = new Padding(0, 3, 0, 3) };
        page.Controls.Add(_routeMap);
        page.Controls.Add(_mapRow);
        _mapPlace.SelectedIndexChanged += (_, _) => { if (_fillingMap || _mapPlace.SelectedItem is not MapPlace p) return; _mapPicked = p.Place.Key; FillMap(); };
        _mapWhole.Click += (_, _) => _routeMap.Frame();
        _tips.SetToolTip(_mapWhole, "Shows every spot of the route again");
        _tips.SetToolTip(_mapPlace, "The places this character is put in the game");
        _tips.SetToolTip(_mapAdd, "Click this, then the map: the character goes there from the time bar’s time on, until its next step");
        _mapAdd.Click += (_, _) => { _routeMap.Adding = !_routeMap.Adding; ViewNote(false); };
        _routeMap.Added += AddStop;
        _routeMap.Moved += (stop, to) => EditStop(stop, (s, p) => _session.MoveStop(s, p, stop.Step.Entry, to.X, to.Y, to.Z), to);
        _routeMap.Turned += (stop, turn) => EditStop(stop, (s, p) => _session.MoveStop(s, p, stop.Step.Entry, stop.X, stop.Y, stop.Z, turn));
        _routeMap.MenuAsked += MapMenu;
        _routeMap.Picked += stop =>
        {
            if (_current is not { } s) return;
            _timeline.PlayheadMinute = stop.Step.Start % Timeline.Day;
            _timeline.Select(StepKey.Of(s, stop.Step));
        };
        return page;
    }

    void EditStop(RouteStop stop, Func<CharacterSchedule, PlacementKey, EditOutcome> edit, WalkSpot? to = null)
    {
        if (_current is not { InPack: false } s || _routeMap.Route is not { } route) return;
        RouteReported(edit(s, route.Place.Id), to);
    }

    void AddStop(WalkSpot to)
    {
        _routeMap.Adding = false;
        ViewNote(false);
        if (_current is not { InPack: false } s || _routeMap.Route is not { } route) return;
        int minute = StopMinute(route.Table, _timeline.PlayheadMinute);
        var o = _session.AddStop(s, route.Table.Index, route.Place.Id, minute, to.X, to.Y, to.Z);
        RouteReported(o, to);
        if (!o.Ok) return;
        _timeline.PlayheadMinute = minute;
        _timeline.Reselect(s, route.Table.Index, minute);
        FillMap();
    }

    /// When a new stop starts: the time bar's minute, or the middle of the step when that is the step's own start (the
    /// step keeps some of its time at its own spot).
    internal static int StopMinute(ScheduleTable t, int minute) =>
        Timeline.At(t, minute) is { } seg && (minute - seg.Start + Timeline.Day) % Timeline.Day < 10 && seg.Minutes >= 20
            ? (seg.Start + seg.Minutes / 2 / 10 * 10) % Timeline.Day : minute;

    /// The status line says what a route edit did, and whether a way leads to the new spot.
    void RouteReported(EditOutcome o, WalkSpot? to)
    {
        if (!o.Ok) { _status.Text = o.Result.Errors.FirstOrDefault() ?? o.Label; return; }
        string said = o.Result.Done.FirstOrDefault() ?? o.Label;
        if (to is { Island: >= 0 } && _routeMap.Route is { } route && _ground?.Near(route.Place.X, route.Place.Z, route.Place.Y) is { } home && home.Island != to.Island)
            said += ".  ⚠ " + Loc.T("No way on foot leads there from where the character starts.");
        else if (o.Result.Notes.FirstOrDefault() is { } note) said += ".  " + note;
        _status.Text = said;
    }

    void MapMenu(RouteStop? stop, WalkSpot? ground, Point at)
    {
        if (_current is not { InPack: false } s || _routeMap.Route is not { } route || _ground == null) return;
        var menu = new ContextMenuStrip();
        if (stop != null)
            menu.Items.Add("Remove this stop", null, (_, _) => EditStop(stop, (who, p) => _session.RemoveStop(who, route.Table.Index, p, stop.Step.Entry))).Enabled = _session.IsAddedStop(route.Place.Id, stop.Step.Entry);
        else
            menu.Items.Add("Add a stop here", null, (_, _) => { if (ground != null) AddStop(ground); }).Enabled = ground != null;
        Theme.Apply(menu);
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(_routeMap, at);
    }

    /// The table whose day is on the map: the picked step's, else the first with steps.
    ScheduleTable? MapTable() => _timeline.Selected is { } seg && _timeline.SelectedSchedule == _current ? seg.Table : _current?.Tables.FirstOrDefault(t => t.Entries.Count > 0);

    /// The route as the session has it now; nothing while the view isn't shown.
    void FillMap()
    {
        if (_mapRow == null || _tabs.Selected != MapView) return;
        if (_mapOf != _current?.Name) { _mapOf = _current?.Name; _mapPicked = null; }
        var day = Day();
        var places = day?.Places ?? [];
        var chosen = places.FirstOrDefault(p => p.Key == _mapPicked) ?? StepPlace();
        _fillingMap = true;
        try
        {
            _mapPlace.Items.Clear();
            foreach (var g in places.GroupBy(p => p.Where))
            {
                int n = 0;
                foreach (var p in g) _mapPlace.Items.Add(new MapPlace(p, g.Count() > 1 ? $"{g.Key} ({++n})" : g.Key));
            }
            _mapPlace.SelectedItem = _mapPlace.Items.Cast<MapPlace>().FirstOrDefault(p => p.Place.Key == chosen?.Key);
            _mapPlace.Enabled = _mapPlace.Items.Count > 1;
        }
        finally { _fillingMap = false; }
        var map = chosen == null ? null : AreaMaps.Of(_studio, chosen.Placement.Scene);
        _mapWhole.Enabled = map != null;
        _routeMap.Empty = _current == null ? "Choose a character on the left."
            : day is not { PlacesKnown: true } ? "Reading where it is placed…"
            : chosen == null ? "This character isn’t placed in any scene."
            : map == null ? "The game has no map of this place."
            : "Reading the map…";
        _routeMap.ShowRoute(chosen != null && map != null && MapTable() is { } t ? NpcRoute.Of(t, chosen.Placement) : null, MapMinute());
        _mapAdd.Enabled = _ground != null && _routeMap.Route != null && _current is { InPack: false };
        if (map == _mapAsked) return;
        _ground = null; _routeMap.Ground = null; _mapAdd.Enabled = _routeMap.Adding = false;
        _mapAsked = map;
        _routeMap.ShowMap(null, null);
        if (map != null) _ = ReadMap(map, chosen!.Placement.Scene);
    }

    /// The minute the gold mark is for: the picked step's, else the time bar's.
    int MapMinute() => _timeline.Selected is { } seg && !seg.Contains(_timeline.PlayheadMinute) ? seg.Start % Timeline.Day : _timeline.PlayheadMinute;

    async Task ReadMap(AreaMap map, string scene)
    {
        Bitmap? picture = null;
        try { picture = await Task.Run(() => AreaMaps.TextureOf(_studio, map) is { } tex ? WindowsImageCodec.ToBitmap(tex) : null); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException) { }
        if (IsDisposed || _mapAsked != map) { picture?.Dispose(); return; }
        if (picture == null) _routeMap.Empty = "The map couldn’t be read from your game dump.";
        _routeMap.ShowMap(map, picture);
        // the marks can be moved once the ground is read (the picture doesn't wait for it)
        WalkGround? ground = null;
        try { ground = await Task.Run(() => WalkGround.Of(_studio, scene)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException) { }
        if (IsDisposed || _mapAsked != map) return;
        _ground = ground;
        _routeMap.Ground = ground == null || _current is { InPack: true } ? null : (x, z, y) => ground.Near(x, z, y, _routeMap.Route is { } r && ground.Near(r.Place.X, r.Place.Z, r.Place.Y) is { } home ? home.Island : -1);
        _mapAdd.Enabled = _routeMap.Ground != null && _routeMap.Route != null;
    }

    /// The map's picture is let go when the view is left (11 MB).
    void LeaveMap() { _mapAsked = null; _ground = null; _routeMap.Ground = null; _routeMap.Adding = false; _routeMap.ShowMap(null, null); }

    internal RouteMap RouteMapView => _routeMap;
    internal bool SwitchFits => _tabs.Fits && _tabs.Right <= _tabs.Parent!.ClientSize.Width;
    internal bool GroundReady => _routeMap.Ground != null;
    internal bool MapReady => _routeMap.Map != null;
}
