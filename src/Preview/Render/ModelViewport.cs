using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Common;
using OpenTK.GLControl;
using OotModStudio.Preview.Animation;
using OotModStudio.Preview.GameDraw;

namespace OotModStudio.Preview.Render;

/// The preview's lights: the usual one from over the viewer's shoulder, and fixed ones roughly like the game's places.
public enum PreviewLight { Follows, Day, Indoors, Night }

/// OpenGL 3.3 core viewport for a skinned PreviewModel plus bone attachments.
///
/// Skinning: GPU. Every mesh is uploaded once into a static VBO (bind-pose position/normal/uv, 8 bone indices,
/// 8 weights). SetPose computes World/Skin matrices on the CPU (a few hundred 4x4 multiplies) and the next frame
/// uploads them into an RGBA32F texture (4 texels per bone) that the vertex shader reads with texelFetch.
/// Rendering is on demand (Invalidate); set Animate = true for a continuous loop that raises BeforeRender each frame.
[ToolboxItem(true)]
public partial class ModelViewport : GLControl
{
    // ----- public state -------------------------------------------------------------------------------------------

    public OrbitCamera Camera { get; } = new();

    /// Raised at the start of each rendered frame (on the UI thread). In Animate mode the host advances its
    /// animation here and calls SetPose.
    public event EventHandler? BeforeRender;

    /// Attachments drawn with Offset * (character bone world matrix). Call Invalidate() after editing the list.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public List<Attachment> Attachments { get; } = [];

    /// Bones whose meshes are hidden: a mesh is skipped when every referenced vertex's dominant bone is in this set
    /// or is a descendant of a bone in this set.
    /// Call Invalidate() after editing.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HashSet<string> HiddenBones { get; } = new(StringComparer.Ordinal);
    /// Meshes (by preview mesh name) not drawn: the Parts lists' unticked parts.
    public HashSet<string> HiddenParts { get; } = new(StringComparer.Ordinal);

    // ----- what the game draws (GameDrawScene puts these; empty / 0 / off by default: the picture as it always was)

    /// The character's materials not drawn (the game's hide groups for the worn armour). Cleared when Model changes.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HashSet<string> HiddenMaterials { get; } = new(StringComparer.Ordinal);

    /// Models posed by copying the character's bones of the same names (the game's worn tunics, gauntlets, boots).
    /// Cleared when Model changes. Call Invalidate() after editing.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public List<BoundModel> BoundModels { get; } = [];

    /// The detail level drawn, 0 = nearest (each model draws its own level of this index, or its last).
    [DefaultValue(0)]
    public int DetailLevel { get => _lod; set { value = Math.Max(0, value); if (_lod == value) return; _lod = value; Invalidate(); } }
    int _lod;

    /// The game's helper-bone rule for the character (wrist, elbow and cuff helpers driven from the pose); null: the
    /// pose as given. Cleared when Model changes (it is made for one model).
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HelperBones? HelperRule { get => _helper; set { if (ReferenceEquals(_helper, value)) return; _helper = value; if (_lastPose != null) SetPose(_lastPose); } }
    HelperBones? _helper;
    Pose? _lastPose;
    /// The pose last set (before the helper rule; null: the bind pose): the clip check's "this pose".
    [Browsable(false)] public Pose? CurrentPose => _lastPose;

    /// A world point on the control (pixels), or null when it is behind the camera: hover labels over the model.
    public PointF? ToScreen(Vector3 world)
    {
        int w = Math.Max(1, ClientSize.Width), h = Math.Max(1, ClientSize.Height);
        var clip = Vector4.Transform(new Vector4(world, 1), Camera.View * Camera.Projection(w / (float)h));
        if (clip.W <= 1e-6f) return null;
        return new PointF((clip.X / clip.W * 0.5f + 0.5f) * w, (1 - (clip.Y / clip.W * 0.5f + 0.5f)) * h);
    }

    /// Multiply the base colour by the vertex colours (_c0) on materials whose shader reads them
    /// (<see cref="PreviewMaterial.VertexColours"/>). Off by default.
    [DefaultValue(false)] public bool ShowVertexColours { get => _vcol; set { _vcol = value; Invalidate(); } }
    bool _vcol;

    /// Tests: draw with the old pow(1/2.2) output curve, to measure the sRGB curve's change (PREV-GAMMA).
    internal static bool LegacyCurveForTests { get; set; }
    /// Tests: draw the eye layers as plain materials, as the preview used to (before/after pictures).
    internal static bool EyeLayersOffForTests { get; set; }

    /// Raised after <see cref="Model"/> changes (what the game draws is worked out again for the new model).
    public event EventHandler? ModelChanged;

    /// Per-material albedo override: material name -> texture name (null = use the material's own). Called per material per frame.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string, string?>? TextureOverride { get; set; }
    /// The same for a material's maps, by sampler.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string, string, string?>? MapOverride { get; set; }

    /// CPU milliseconds spent in the last Render (bone upload + draw submission + swap).
    [Browsable(false)] public double LastFrameMilliseconds { get; private set; }

    /// World matrices of the current pose (character model), empty when no model.
    [Browsable(false)] public IReadOnlyList<Matrix4x4> BoneWorld => _world;

    PreviewModel? _model;
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public PreviewModel? Model
    {
        get => _model;
        set
        {
            if (ReferenceEquals(_model, value)) return;
            var selected = JointEditHost != null && _model is { } was && value != null ? _selected.Where(i => i < was.Bones.Count).Select(i => was.Bones[i].Name).ToList() : [];
            _model = value;
            HiddenMaterials.Clear(); BoundModels.Clear(); _helper = null; _lastPose = null;
            ForgetComing();
            ForgetJointEdits();   // joint moves belong to the model they were made on
            foreach (var n in selected) if (value!.Bone(n) is var b and >= 0) _selected.Add(b);   // the same model built again: the same joints stay selected
            _pruneTextures = true;   // the previous model's GL textures go on the next frame (PruneTextures)
            _bounds = value is { Meshes.Count: > 0 } ? value.Bounds() : null;
            if (value != null) SetPose(Pose.Bind(value)); else { _world = []; _skin = []; }
            var was_ = (Camera.Target, Camera.Yaw, Camera.Pitch, Camera.Distance);
            FrameModel();
            if (KeepView && value != null) (Camera.Target, Camera.Yaw, Camera.Pitch, Camera.Distance) = was_;
            ModelChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// The camera goes along with a clip that travels (a run, a roll, a climb).
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool FollowTravel { get; set; }

    /// While set, a new model is seen from where the last one was (the same model read again), not framed afresh.
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool KeepView { get; set; }

    ITextureSource? _textures;
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ITextureSource? Textures
    {
        get => _textures;
        set { _textures = value; ClearTextureCache(); }
    }

    bool _textured = true, _skeleton, _wire, _grid = true, _animate, _shadow = true;
    static readonly Color DefaultGradient = Color.FromArgb(56, 58, 64);
    Color _bg = DefaultGradient;
    ViewportBackground _bgMode = ViewportBackground.Gradient;
    Color _vCenter = ColorTranslator.FromHtml("#2B2118"), _vEdge = ColorTranslator.FromHtml("#120D09"),
          _vRim = Color.FromArgb(153, 0x7A, 0x5A, 0x2E), _vOutside = ColorTranslator.FromHtml("#1E1610");
    float _vFeather = 0.03f;

    [DefaultValue(true)] public bool Textured { get => _textured; set { _textured = value; Invalidate(); } }
    [DefaultValue(false)] public bool ShowSkeleton { get => _skeleton; set { _skeleton = value; JointsChanged(); } }
    [DefaultValue(false)] public bool Wireframe { get => _wire; set { _wire = value; Invalidate(); } }
    /// Ground grid at y = 0. Defaults to true in Gradient mode; switching Background to Vignette turns it off
    /// (set it again afterwards to override).
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] public bool ShowGrid { get => _grid; set { _grid = value; Invalidate(); } }
    /// Soft dark contact blob under the model at its lowest bind-pose point.
    [DefaultValue(true)] public bool GroundShadow { get => _shadow; set { _shadow = value; Invalidate(); } }

    /// Background style: vertical gradient (from GradientColor) or a game-menu style oval vignette.
    [DefaultValue(ViewportBackground.Gradient)]
    public ViewportBackground Background
    {
        get => _bgMode;
        set { if (_bgMode == value) return; _bgMode = value; _grid = value == ViewportBackground.Gradient; Invalidate(); }
    }
    /// Gradient base colour: the top of the viewport is slightly lighter, the bottom darker. Use a light colour for light themes.
    public Color GradientColor { get => _bg; set { _bg = value; Invalidate(); } }
    bool ShouldSerializeGradientColor() => _bg != DefaultGradient;
    void ResetGradientColor() => GradientColor = DefaultGradient;
    /// Vignette colour at the centre of the oval.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] public Color VignetteCenter { get => _vCenter; set { _vCenter = value; Invalidate(); } }
    /// Vignette colour at the inner edge of the oval.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] public Color VignetteEdge { get => _vEdge; set { _vEdge = value; Invalidate(); } }
    /// Feathered rim drawn on the oval boundary; its alpha is the rim opacity.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] public Color VignetteRim { get => _vRim; set { _vRim = value; Invalidate(); } }
    /// The vignette as a liquid-glass rounded rectangle filling the view (the app's 3D previews), not the oval.
    [DefaultValue(false)] public bool GlassFrame { get; set { field = value; Invalidate(); } }
    /// The glass rectangle's corner radius, px.
    [DefaultValue(18f)] public float GlassRadius { get; set { field = value; Invalidate(); } } = 18f;
    /// The glass rim's width, px.
    [DefaultValue(10f)] public float GlassWidth { get; set { field = value; Invalidate(); } } = 10f;
    /// Fill outside the oval.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] public Color VignetteOutside { get => _vOutside; set { _vOutside = value; Invalidate(); } }
    /// Rim feather half-width as a fraction of the oval radius (default 0.03).
    [DefaultValue(0.03f)] public float VignetteFeather { get => _vFeather; set { _vFeather = Math.Clamp(value, 0.001f, 0.2f); Invalidate(); } }

    /// Continuous rendering (vsync-throttled) while the app is idle and this viewport can be seen. BeforeRender fires
    /// every frame. A hidden viewport (another tab showing) or one that isn't animating costs nothing: it is not
    /// in the idle pump at all. Hosts set this only while something plays.
    [DefaultValue(false)]
    public bool Animate
    {
        get => _animate;
        set
        {
            if (_animate == value) return;
            _animate = value;
            UpdatePump();
            Invalidate();
        }
    }

    // ----- construction -------------------------------------------------------------------------------------------

    public ModelViewport() : base(MakeSettings())
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    /// The light 3D mode for every viewport made from now on, and for the frame rate of all: no MSAA, at most 30 frames
    /// a second while animating (textures at most 1024 px: the host's texture libraries, TextureLibrary.MaxSize).
    /// For low-RAM or weak-GPU PCs (PreviewBudget.LightByDefault), or chosen in Settings.
    public static bool Light { get; set; }

    /// GL 3.3 core; 4× MSAA unless the probe could only make a context without it, or light mode is on.
    static GLControlSettings MakeSettings()
    {
        // probe once, before the first context is asked for (only on the window thread: GLFW makes windows only there)
        if (Program.MainThreadId is not { } main || main == Environment.CurrentManagedThreadId) GlSupport.EnsureProbed();
        return new GLControlSettings
        {
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.ForwardCompatible,
            NumberOfSamples = Light ? 0 : GlSupport.Samples,
        };
    }

    /// True when this viewport's GL context couldn't be made: it paints a plain "unavailable" panel instead.
    [Browsable(false)] public bool ContextFailed { get; private set; }

    // ----- pose ---------------------------------------------------------------------------------------------------

    Matrix4x4[] _world = [], _skin = [];
    bool _skinDirty = true;

    float[]?[]? _highlight; PreviewModel? _highlightFor; bool _highlightDirty;

    // repaints while a picked mark is up, for its pulse
    System.Windows.Forms.Timer? _pulse;

    /// Tints vertices of the character model red: per mesh, per vertex 0..1 (null mesh = none). Null clears it.
    /// Below zero is the picked part's mark instead, pulsing between two colours.
    /// Cleared automatically when <see cref="Model"/> changes.
    public void SetHighlight(float[]?[]? perMeshVertex)
    {
        _highlight = perMeshVertex; _highlightFor = _model; _highlightDirty = true;
        bool picked = perMeshVertex?.Any(m => m is { Length: > 0 } && m[0] < 0) == true;
        if (picked && _pulse == null) { _pulse = new() { Interval = 66 }; _pulse.Tick += (_, _) => Invalidate(); }
        if (_pulse != null) _pulse.Enabled = picked;
        Invalidate();
    }

    void UploadHighlight(GpuModel g)
    {
        if (!_highlightDirty && ReferenceEquals(_highlightFor, g.Model)) return;
        var h = ReferenceEquals(_highlightFor, g.Model) ? _highlight : null;
        for (int i = 0; i < g.Meshes.Length; i++)
            if (h != null && i < h.Length && h[i] != null) g.SetHighlight(i, h[i]);
            else if (g.Meshes[i].HighlightVbo != 0) g.SetHighlight(i, null);
        _highlightDirty = false; _highlightFor = g.Model;
        if (h == null) { _highlight = null; if (_pulse != null) _pulse.Enabled = false; }
    }

    /// Re-poses the character. Matrices are computed now; the GPU upload happens on the next frame.
    public void SetPose(Pose pose)
    {
        var m = _model;
        if (m == null) return;
        if (pose == null || pose.Rotation.Length != m.Bones.Count) pose = Pose.Bind(m);
        _lastPose = pose;
        pose = JointEdits.Apply(m, pose, ClipState?.Invoke().Frame);   // joints moved by hand (the skeleton editor)
        pose = GamePose.Apply(m, pose, _helper);   // the game's helper-bone rule, when one is set
        var w = m.World(pose);
        var s = new Matrix4x4[w.Length];
        for (int i = 0; i < w.Length; i++) s[i] = m.Bones[i].InverseBind * w[i];
        _world = w; _skin = s; _skinDirty = true;
        _wentTo = default;
        int hips = !FollowTravel ? -1 : m.Bone("Waist") is var b and >= 0 ? b : m.Bones.Count > 0 ? 0 : -1;
        if (hips < 0 || _bounds is not { } size) Camera.StayPut();
        else { _wentTo = w[hips].Translation - m.Bones[hips].BindWorld.Translation; Camera.Follow(default, _wentTo, size.Max.Y - size.Min.Y); }
        if (!_animate) Invalidate();
    }

    // ----- camera -------------------------------------------------------------------------------------------------

    /// Fits the camera to the model bounds (front view, slightly above).
    public void FrameModel()
    {
        Camera.Yaw = 0; Camera.Pitch = 0.12f;
        var (min, max) = _model is { Meshes.Count: > 0 } m ? m.Bounds() : (new Vector3(-0.5f, 0, -0.5f), new Vector3(0.5f, 1.8f, 0.5f));
        if (!float.IsFinite(min.X) || !float.IsFinite(max.X)) (min, max) = (Vector3.Zero, Vector3.One);
        Camera.Frame(min, max, Aspect);
        Invalidate();
    }

    float Aspect => ClientSize.Height > 0 ? ClientSize.Width / (float)ClientSize.Height : 1f;

    /// Asked before the viewport uses the mouse (the frame whose edges it covers).
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public IMouseFirst? MouseFirst { get; set; }

    Point _last;
    MouseButtons _drag;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (MouseFirst?.Down(this, e) == true) { Capture = true; return; }
        Focus();
        _last = e.Location; _drag = e.Button;
        Capture = true;
        JointMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        MouseFirst?.Up();
        JointMouseUp(e);
        _drag = MouseButtons.None; Capture = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag == MouseButtons.None) { MouseFirst?.Move(this, e); HoverRing(e.Location); return; }
        int dx = e.X - _last.X, dy = e.Y - _last.Y;
        _last = e.Location;
        if (JointMouseMove(e, dx, dy)) return;
        if (_drag == MouseButtons.Left) Camera.Orbit(-dx * 0.01f, dy * 0.01f);
        else if (_drag is MouseButtons.Right or MouseButtons.Middle) Camera.Pan(dx, dy, ClientSize.Height);
        else return;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (JointWheel(e.Delta)) return;   // the skeleton editor: twist the selected joints
        Camera.Zoom(MathF.Pow(0.85f, e.Delta / 120f));
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left) FrameModel();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.F && e.Modifiers == Keys.None) { FrameModel(); e.Handled = true; }
        if (e.KeyCode == Keys.L && e.Modifiers == Keys.None) { Lighting = (PreviewLight)(((int)Lighting + 1) % 4); e.Handled = true; }
        else JointKeyDown(e);
    }

    // ----- frame loop ---------------------------------------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        if (DesignMode || ContextFailed)
        {
            e.Graphics.Clear(_bgMode == ViewportBackground.Vignette ? _vOutside : _bg);
            if (ContextFailed)
                TextRenderer.DrawText(e.Graphics, "3D preview unavailable (OpenGL 3.3 needed)", Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }
        Render();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { if (DesignMode || ContextFailed) base.OnPaintBackground(e); }

    protected override void OnResize(EventArgs e)
    {
        if (ContextFailed) { Invalidate(); return; }
        try { base.OnResize(e); } catch (Exception ex) { ContextFailed = true; Debug.WriteLine("ModelViewport resize: " + ex.Message); }
        Invalidate();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeMsg { public IntPtr hWnd; public uint msg; public IntPtr wParam, lParam; public uint time; public Point p; }
    [DllImport("user32.dll")] static extern bool PeekMessage(out NativeMsg m, IntPtr h, uint min, uint max, uint remove);

    // One idle pump for every viewport that is animating and visible. A viewport joins it when Animate is on and it
    // can be seen, and leaves when either stops being true, so the app's idle handler list is empty otherwise.
    [ThreadStatic] static List<ModelViewport>? _pumped;
    [ThreadStatic] static bool _pumpHooked;

    void UpdatePump()
    {
        var list = _pumped ??= [];
        bool want = _animate && !IsDisposed && !Disposing && IsHandleCreated && Visible;
        if (want == list.Contains(this)) return;
        if (want) list.Add(this); else list.Remove(this);
        if (list.Count > 0 && !_pumpHooked) { Application.Idle += Pump; _pumpHooked = true; }
        else if (list.Count == 0 && _pumpHooked) { Application.Idle -= Pump; _pumpHooked = false; }
    }

    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); UpdatePump(); }
    protected override void OnHandleCreated(EventArgs e)
    {
        // A driver without the GL version (or the pixel format) throws here, from inside the window's creation, where
        // nothing else would catch it: the viewport paints a plain panel instead of the app showing an error dialog.
        try { base.OnHandleCreated(e); }
        catch (Exception ex)
        {
            ContextFailed = true;
            Debug.WriteLine("ModelViewport: no GL context: " + ex.Message);
        }
        UpdatePump();
    }

    // Frames are capped without spinning: when a frame took less than this (no vsync: some drivers, remote sessions)
    // the pump stops and a timer brings the next one, instead of sleeping on the UI thread.
    static readonly long MinFrameTicks = Stopwatch.Frequency / 250;
    // Light mode: at most 30 frames a second (half the work of vsync's 60 on a weak GPU; clips keep their time).
    static readonly long LightFrameTicks = Stopwatch.Frequency / 30;
    // A viewport whose window isn't the active one (another program in front, the window covered) plays on at about
    // 15 frames a second: the clip keeps its time (the host advances by the clock), at a fraction of the work.
    static readonly long BackgroundFrameTicks = Stopwatch.Frequency / 15;
    [ThreadStatic] static System.Windows.Forms.Timer? _wake;
    [ThreadStatic] static long _lastPass;
    long _lastFrame;

    /// Whether <paramref name="vp"/>'s window is the one the user is working in (or one of its own windows is).
    static bool InFront(ModelViewport vp)
    {
        var active = Form.ActiveForm;
        if (active == null || vp.FindForm() is not { } form) return false;
        for (var f = active; f != null; f = f.Owner) if (f == form) return true;
        return false;
    }

    /// Brings the pump back after <paramref name="ms"/> (a WinForms timer: its tick is a message, and after it the
    /// idle event runs the pump again).
    static void WakeIn(int ms)
    {
        if (_wake == null)
        {
            _wake = new System.Windows.Forms.Timer();
            _wake.Tick += (_, _) => { _wake!.Stop(); if (_pumped is { Count: > 0 }) Pump(null, EventArgs.Empty); };
        }
        _wake.Interval = Math.Max(1, ms);
        if (!_wake.Enabled) _wake.Start();
    }

    static void Pump(object? sender, EventArgs e)
    {
        var list = _pumped;
        while (list is { Count: > 0 } && !PeekMessage(out _, IntPtr.Zero, 0, 0, 0))
        {
            long start = Stopwatch.GetTimestamp();
            // the last pass was quicker than a frame (no vsync to wait on, or light mode's 30 fps): the timer brings the next one
            long min = Light ? LightFrameTicks : MinFrameTicks;
            if (start - _lastPass < min) { WakeIn((int)Math.Ceiling((min - (start - _lastPass)) * 1000.0 / Stopwatch.Frequency)); return; }
            _lastPass = start;
            bool drew = false;
            long soonest = long.MaxValue;   // ticks until a background viewport's next frame
            foreach (var vp in list.ToArray())
            {
                // Windows Forms doesn't tell a control that its parent was hidden (only that it is seen again)
                if (vp.IsDisposed || !vp._animate || !vp.Visible) { vp.UpdatePump(); continue; }
                if (vp.Width <= 0 || vp.Height <= 0 || vp.FindForm() is { WindowState: FormWindowState.Minimized }) continue;
                if (!InFront(vp))
                {
                    long due = vp._lastFrame + BackgroundFrameTicks - start;
                    if (due > 0) { soonest = Math.Min(soonest, due); continue; }
                }
                vp._lastFrame = start;
                vp.Render();
                drew = true;
            }
            if (!drew)
            {
                // all in the background: sleep (as a timer) until the first is due; minimised: the next message
                // (restore) brings the pump back
                if (soonest != long.MaxValue) WakeIn((int)Math.Ceiling(soonest * 1000.0 / Stopwatch.Frequency));
                return;
            }
        }
    }

    /// Renders one frame to the window now.
    public void Render()
    {
        if (DesignMode || ContextFailed || !IsHandleCreated || IsDisposed || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        if (_drawing) { (_askedMeanwhile ??= []).Add(this); return; }
        var sw = Stopwatch.StartNew();
        MakeCurrent();
        if (!EnsureGl()) return;
        BeforeRender?.Invoke(this, EventArgs.Empty);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        Draw(ClientSize.Width, ClientSize.Height);
        SwapBuffers();
        LastFrameMilliseconds = sw.Elapsed.TotalMilliseconds;
    }

    /// A preview on this thread is being drawn. Waiting for a texture lets Windows hand over a repaint in the middle of it,
    /// of this preview or another: it would leave its own buffer and settings behind, and the picture came out empty.
    /// The repaints asked for meanwhile come after it.
    [ThreadStatic] static bool _drawing;
    [ThreadStatic] static List<ModelViewport>? _askedMeanwhile;

    void Draw(int w, int h)
    {
        bool within = _drawing;
        _drawing = true;
        try { DrawScene(w, h); }
        finally
        {
            _drawing = within;
            if (!within && _askedMeanwhile is { Count: > 0 } asked) { _askedMeanwhile = null; foreach (var v in asked) if (!v.IsDisposed) v.Invalidate(); }
        }
    }

    // ----- GL state -----------------------------------------------------------------------------------------------

    bool _glReady, _glFailed;
    GlProgram? _meshProg, _lineProg, _bgProg, _vigProg, _shadowProg;
    int _emptyVao, _lineVao, _lineVbo;
    float _maxAniso;
    readonly Dictionary<PreviewModel, GpuModel> _gpu = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<string, int> _texCache = new(StringComparer.Ordinal);   // 0 = known missing
    /// Per uploaded texture: a red-channel mask (EyeLayers.IsRedMask) and sRGB-decoded by GL (for the eye-shadow overlay).
    readonly Dictionary<string, (bool RedMask, bool Srgb)> _texInfo = new(StringComparer.Ordinal);
    PreviewModel? _uploadedFor;

    bool EnsureGl()
    {
        if (_glReady) return true;
        if (_glFailed) return false;
        try
        {
            _meshProg = new GlProgram(GlShaders.MeshVs, GlShaders.MeshFs);
            _lineProg = new GlProgram(GlShaders.LineVs, GlShaders.LineFs);
            _bgProg = new GlProgram(GlShaders.BgVs, GlShaders.BgFs);
            _vigProg = new GlProgram(GlShaders.BgVs, GlShaders.VignetteFs);
            _shadowProg = new GlProgram(GlShaders.ShadowVs, GlShaders.ShadowFs);
            _emptyVao = GL.GenVertexArray();
            _lineVao = GL.GenVertexArray();
            _lineVbo = GL.GenBuffer();
            GL.BindVertexArray(_lineVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _lineVbo);
            GL.EnableVertexAttribArray(0); GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 28, 0);
            GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 28, 12);
            GL.BindVertexArray(0);
            for (int i = 0, n = GL.GetInteger(GetPName.NumExtensions); i < n; i++)
                if (GL.GetString(StringNameIndexed.Extensions, i) is "GL_EXT_texture_filter_anisotropic" or "GL_ARB_texture_filter_anisotropic")
                    { GL.GetFloat((GetPName)0x84FF, out _maxAniso); break; }
            try { Context.SwapInterval = 1; } catch { }
            _glReady = true;
            return true;
        }
        catch (Exception ex)
        {
            _glFailed = true;
            Debug.WriteLine("ModelViewport GL init failed: " + ex);
            return false;
        }
    }

    GpuModel Gpu(PreviewModel m)
    {
        if (!_gpu.TryGetValue(m, out var g)) _gpu[m] = g = new GpuModel(m);
        return g;
    }

    void PruneGpu()
    {
        if (_gpu.Count == 0) return;
        List<PreviewModel>? dead = null;
        foreach (var k in _gpu.Keys)
            if (!ReferenceEquals(k, _model) && !Attachments.Exists(a => ReferenceEquals(a.Model, k)) && !BoundModels.Exists(b => ReferenceEquals(b.Model, k))) (dead ??= []).Add(k);
        if (dead == null) return;
        foreach (var k in dead) { _gpu[k].Dispose(); _gpu.Remove(k); }
    }

    bool _pruneTextures;

    /// Frees the GL textures no shown model uses any more (the model or an attachment changed): browsing used to only
    /// add (15 textures for one character, 94 after 20, about 215 MB of VRAM). Face textures a clip switches to stay
    /// until the model changes.
    void PruneTextures()
    {
        if (!_pruneTextures) return;
        _pruneTextures = false;
        if (_texCache.Count == 0) return;
        var keep = new HashSet<string>(StringComparer.Ordinal);
        void Uses(PreviewModel? m) { if (m != null) foreach (var mat in m.Materials) foreach (var t in mat.Textures.Values) keep.Add(t); }
        Uses(_model);
        foreach (var a in Attachments) Uses(a.Model);
        foreach (var b in BoundModels) Uses(b.Model);
        List<string>? dead = null;
        bool Kept(string name) => keep.Contains(name) || _madeFrom.TryGetValue(name, out var from) && Array.TrueForAll(from, keep.Contains);
        foreach (var (name, id) in _texCache) if (!Kept(name)) { (dead ??= []).Add(name); if (id != 0) GL.DeleteTexture(id); }
        if (dead != null) foreach (var n in dead) { _texCache.Remove(n); _texInfo.Remove(n); _madeFrom.Remove(n); }
    }

    /// The textures it draws with: its models' base colours, the eyeballs' and maps it made pictures of, and those a clip
    /// switched to (eyes, mouths).
    public List<string> TextureNames()
    {
        var names = new HashSet<string>(_texCache.Keys.Where(k => !_madeFrom.ContainsKey(k)), StringComparer.Ordinal);
        foreach (var from in _madeFrom.Values) names.UnionWith(from);
        void Uses(PreviewModel? m) { if (m != null) foreach (var mat in m.Materials) { if (mat.Albedo is { } a) names.Add(a); if (mat.AlbedoSlotTexture is { } s) names.Add(s); } }
        Uses(_model);
        foreach (var a in Attachments) Uses(a.Model);
        return [.. names];
    }

    /// Drops all cached GL textures (e.g. after the texture source learned new textures).
    public void ClearTextureCache()
    {
        if (_texCache.Count > 0 && IsHandleCreated && _glReady)
        {
            MakeCurrent();
            foreach (var t in _texCache.Values) if (t != 0) GL.DeleteTexture(t);
        }
        _texCache.Clear(); _texInfo.Clear(); _madeFrom.Clear(); ForgetComing();
        Invalidate();
    }

    /// Drops the pictures <paramref name="gone"/> names, and those made from them, to be read again (the colour
    /// sliders repaint a few while the rest stay).
    public void ForgetTextures(Func<string, bool> gone)
    {
        var dead = _texCache.Keys.Where(k => gone(k) || _madeFrom.TryGetValue(k, out var from) && from.Any(gone)).ToList();
        if (dead.Count > 0 && IsHandleCreated && _glReady) MakeCurrent();
        foreach (var n in dead)
        {
            if (_texCache[n] != 0 && IsHandleCreated && _glReady) GL.DeleteTexture(_texCache[n]);
            _texCache.Remove(n); _texInfo.Remove(n); _madeFrom.Remove(n);
        }
        Invalidate();
    }

    int Texture(string? name)
    {
        if (string.IsNullOrEmpty(name) || _textures == null) return 0;
        if (_texCache.TryGetValue(name, out int t)) return t;
        DecodedTexture? d = null;
        try { d = _textures.Get(name); } catch (Exception ex) { Debug.WriteLine($"Texture {name}: {ex.Message}"); }
        if (d == null || d.Width <= 0 || d.Height <= 0 || d.Rgba.Length < d.Width * d.Height * 4) return _texCache[name] = 0;
        _texInfo[name] = (EyeLayers.IsRedMask(d), d.Srgb);
        return _texCache[name] = Upload(d, d.Srgb ? PixelInternalFormat.Srgb8Alpha8 : PixelInternalFormat.Rgba8);
    }

    int Upload(DecodedTexture d, PixelInternalFormat format)
    {
        int t = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, t);
        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        GL.TexImage2D(TextureTarget.Texture2D, 0, format,
            d.Width, d.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, d.Rgba);
        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        if (_maxAniso > 1) GL.TexParameter(TextureTarget.Texture2D, (TextureParameterName)0x84FE, MathF.Min(8f, _maxAniso));
        return t;
    }

    // ----- drawing ------------------------------------------------------------------------------------------------

    static Vector3 Srgb01(Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

    /// Stable pastel tint per material name (linear RGB).
    static Vector3 Tint(string name)
    {
        uint h = 2166136261;
        foreach (char ch in name) h = (h ^ ch) * 16777619;
        float hue = (h % 360) / 360f;
        var c = HsvToRgb(hue, 0.35f, 0.85f);
        // decoded with the curve the output encodes with, so the pastel comes out as designed
        if (LegacyCurveForTests) return new Vector3(MathF.Pow(c.X, 2.2f), MathF.Pow(c.Y, 2.2f), MathF.Pow(c.Z, 2.2f));
        static float Lin(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        return new Vector3(Lin(c.X), Lin(c.Y), Lin(c.Z));
    }

    static Vector3 HsvToRgb(float h, float s, float v)
    {
        float r = MathF.Abs(h * 6 - 3) - 1, g = 2 - MathF.Abs(h * 6 - 2), b = 2 - MathF.Abs(h * 6 - 4);
        var rgb = Vector3.Clamp(new Vector3(r, g, b), Vector3.Zero, Vector3.One);
        return ((rgb - Vector3.One) * s + Vector3.One) * v;
    }

    void DrawScene(int w, int h)
    {
        GL.Viewport(0, 0, w, h);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.Multisample);
        GL.DepthMask(true);
        GL.ClearColor(0, 0, 0, 1);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        // background gradient
        GL.Disable(EnableCap.DepthTest);
        GL.BindVertexArray(_emptyVao);
        if (_bgMode == ViewportBackground.Vignette)
        {
            _vigProg!.Use();
            GL.Uniform2(_vigProg["uSize"], (float)w, (float)h);
            _vigProg.Vec3("uCenter", Srgb01(_vCenter)); _vigProg.Vec3("uEdge", Srgb01(_vEdge)); _vigProg.Vec3("uOutside", Srgb01(_vOutside));
            _vigProg.Vec4("uRim", new Vector4(Srgb01(_vRim), _vRim.A / 255f));
            _vigProg.Float("uFeather", _vFeather);
            GL.Uniform1(_vigProg["uShape"], GlassFrame ? 1 : 0);
            _vigProg.Float("uRadius", GlassRadius);
            _vigProg.Float("uGlass", GlassWidth);
        }
        else
        {
            _bgProg!.Use();
            var top = Srgb01(_bg) * 1.25f + new Vector3(0.03f);
            var bottom = Srgb01(_bg) * 0.55f;
            _bgProg.Vec3("uTop", Vector3.Min(top, Vector3.One)); _bgProg.Vec3("uBottom", bottom);
        }
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        Camera.SceneRadius = MathF.Max(Camera.SceneRadius, 1e-3f);
        var view = Camera.View;
        var vp = view * Camera.Projection(w / (float)h);
        var eye = Camera.Eye;
        // light from the upper-left behind the camera, in world space
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        var back = new Vector3(view.M13, view.M23, view.M33);
        var lightDir = Vector3.Normalize(-right * 0.45f + up * 0.75f + back * 0.6f);

        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);

        PruneGpu();
        PruneTextures();
        var model = _model;
        if (model != null && _shadow) DrawShadow(vp);
        if (model != null)
        {
            var g = Gpu(model);
            if (_skinDirty || !ReferenceEquals(_uploadedFor, model)) { g.UploadBones(_skin); _skinDirty = false; _uploadedFor = model; }
            UploadHighlight(g);
            GL.VertexAttrib1(7, 0f);
            _meshProg!.Use();
            _meshProg.Mat("uViewProj", vp);
            _meshProg.Vec3("uEye", eye);
            _meshProg.Float("uPulse", 0.5f - 0.5f * MathF.Cos(Environment.TickCount64 % 1400 * (MathF.Tau / 1400)));
            var (from, sun, low, high) = _lighting switch
            {
                PreviewLight.Day => (new Vector3(0.4f, 0.8f, 0.45f), new Vector3(0.95f, 0.91f, 0.84f), new Vector3(0.22f, 0.20f, 0.17f), new Vector3(0.46f, 0.52f, 0.64f)),
                PreviewLight.Indoors => (new Vector3(-0.3f, 0.9f, 0.3f), new Vector3(0.70f, 0.52f, 0.34f), new Vector3(0.14f, 0.11f, 0.09f), new Vector3(0.28f, 0.23f, 0.19f)),
                PreviewLight.Night => (new Vector3(0.5f, 0.6f, -0.45f), new Vector3(0.22f, 0.30f, 0.52f), new Vector3(0.04f, 0.05f, 0.08f), new Vector3(0.11f, 0.15f, 0.26f)),
                _ => (lightDir, default(Vector3), new Vector3(0.20f, 0.19f, 0.18f), new Vector3(0.42f, 0.45f, 0.52f)),
            };
            _meshProg.Vec3("uLightDir", Vector3.Normalize(from));
            _meshProg.Vec3("uSun", _lighting == PreviewLight.Follows ? new Vector3(1.0f, 0.97f, 0.92f) * 0.85f : sun);
            _meshProg.Vec3("uAmbLow", low);
            _meshProg.Vec3("uAmbHigh", high);
            _meshProg.Int("uSkinLut", 5);
            _meshProg.Int("uEmission", 4);
            _meshProg.Int("uBones", 0);
            _meshProg.Int("uAlbedo", 1);
            _meshProg.Int("uNormalMap", 2);
            _meshProg.Int("uSurfaceMap", 3);
            _meshProg.Int("uLegacyCurve", LegacyCurveForTests ? 1 : 0);

            DrawModel(g, Matrix4x4.Identity, true, false);
            DrawBound(model, false);
            foreach (var a in Attachments)
            {
                if (!a.Visible || a.Model == null) continue;
                int bi = model.Bone(a.TargetBone);
                var tw = bi >= 0 && bi < _world.Length ? _world[bi] : Matrix4x4.Identity;
                DrawModel(Gpu(a.Model), a.Offset * tw, false, false);
            }
            if (_wire)
            {
                GL.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Line);
                GL.Enable(EnableCap.PolygonOffsetLine);
                GL.PolygonOffset(-1f, -1f);
                GL.Enable(EnableCap.Blend);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                DrawModel(g, Matrix4x4.Identity, true, true);
                DrawBound(model, true);
                foreach (var a in Attachments)
                {
                    if (!a.Visible || a.Model == null) continue;
                    int bi = model.Bone(a.TargetBone);
                    var tw = bi >= 0 && bi < _world.Length ? _world[bi] : Matrix4x4.Identity;
                    DrawModel(Gpu(a.Model), a.Offset * tw, false, true);
                }
                GL.Disable(EnableCap.Blend);
                GL.Disable(EnableCap.PolygonOffsetLine);
                GL.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);
            }
        }

        if (_grid) DrawGrid(vp);
        if (_skeleton && _handles && model != null && _world.Length > 0) { DrawSkeleton(model, vp); DrawRings(w, h); }
        if (_lasso.Count > 1) DrawLasso(w, h);
        GL.BindVertexArray(0);
    }

    (Vector3 Min, Vector3 Max)? _bounds;
    Vector3 _wentTo;   // where a travelling clip took the hips: the shadow goes along
    bool[] _hiddenScratch = [];

    void DrawShadow(Matrix4x4 vp)
    {
        if (_bounds is not { } b || !float.IsFinite(b.Min.X) || !float.IsFinite(b.Max.X)) return;
        var c = (b.Min + b.Max) * 0.5f;
        var ext = b.Max - b.Min;
        float rx = MathF.Max(ext.X, ext.Z * 0.6f) * 0.55f, rz = MathF.Max(ext.Z, ext.X * 0.6f) * 0.55f;
        float minR = MathF.Max(ext.Y, MathF.Max(ext.X, ext.Z)) * 0.18f;
        _shadowProg!.Use();
        _shadowProg.Mat("uViewProj", vp);
        _shadowProg.Vec3("uCenter", new Vector3(c.X + _wentTo.X, b.Min.Y + MathF.Max(ext.Y, 1e-3f) * 0.001f, c.Z + _wentTo.Z));
        GL.Uniform2(_shadowProg["uRadius"], MathF.Max(rx, minR), MathF.Max(rz, minR));
        _shadowProg.Float("uStrength", _bgMode == ViewportBackground.Vignette ? 0.65f : 0.5f);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.BindVertexArray(_emptyVao);
        GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    /// The bound models (worn armour), each posed from the character's bones by name.
    void DrawBound(PreviewModel character, bool wireOverlay)
    {
        foreach (var b in BoundModels)
        {
            if (!b.Visible || b.Model == null || _world.Length != character.Bones.Count) continue;
            var g = Gpu(b.Model);
            g.UploadBones(b.Posed ?? BoneBind.Skin(b.Model, character, _world));
            DrawModel(g, Matrix4x4.Identity, false, wireOverlay, b.HiddenMaterials);
        }
    }

    // DrawModel's scratch: the skin and glow textures per material, and the meshes in drawing order
    (int Lut, int Glow)[] _matExtra = [];
    readonly List<int> _order = [];

    void DrawModel(GpuModel g, Matrix4x4 world, bool character, bool wireOverlay, HashSet<string>? hiddenMaterials = null)
    {
        hiddenMaterials ??= character ? HiddenMaterials : null;
        var m = g.Model;
        var prog = _meshProg!;
        prog.Mat("uModel", world);
        prog.Int("uBoneCount", g.BoneCount);
        prog.Int("uLit", 1);
        bool mapped = _textured && !wireOverlay && _maps != PreviewMaps.None;
        prog.Int("uShow", !mapped || _maps == PreviewMaps.All ? 0 : (int)_maps - (int)PreviewMaps.None);
        prog.Vec4("uFlat", wireOverlay ? new Vector4(0.02f, 0.02f, 0.02f, 0.45f) : Vector4.Zero);

        // Resolve (and lazily upload) every material's texture BEFORE binding the bone texture:
        // uploading binds on the active unit, which would otherwise replace the bone matrices on unit 0.
        if (_matTex.Length < m.Materials.Count) { _matTex = new string?[m.Materials.Count]; _matGl = new int[m.Materials.Count]; _matEye = new EyeLayer[m.Materials.Count]; _matMaps = new (int, int, int)[m.Materials.Count]; }
        var matTex = _matTex;
        var matGl = _matGl;
        var matEye = _matEye;
        bool anyEye = false;
        for (int i = 0; i < m.Materials.Count; i++)
        {
            var mat = m.Materials[i];
            string? ov = null;
            if (TextureOverride != null) { try { ov = TextureOverride(mat.Name); } catch { } }
            matTex[i] = ov ?? mat.Albedo;
            int eyeball = _textured && !wireOverlay && !EyeLayersOffForTests ? EyeTexture(mat, ov) : 0;
            matGl[i] = eyeball != 0 ? eyeball : _textured && !wireOverlay ? Texture(matTex[i]) : 0;
            _matMaps[i] = mapped && _maps != PreviewMaps.Colour && eyeball == 0 ? MapTextures(mat) : default;
            // the game's eye layers (preview only): the lid-shadow mask as a dark overlay (textured only: untextured keeps
            // today's look), the clear cornea shell see-through with a glossy rim (both modes)
            matEye[i] = EyeLayer.None;
            if (_textured && !wireOverlay && !EyeLayersOffForTests && EyeLayers.IsShadowName(mat.RuleName) && mat.ConstantAlbedo == null && Texture(ov ?? EyeLayers.MaskTexture(mat)) == 0) { matEye[i] = EyeLayer.Nothing; continue; }
            if (wireOverlay || EyeLayersOffForTests || !EyeLayers.IsEyeName(mat.RuleName) || !mat.Translucent) continue;
            if (EyeLayers.IsShadowName(mat.RuleName))
            {
                if (!_textured) continue;
                string? mask = ov ?? EyeLayers.MaskTexture(mat);
                int gl = Texture(mask);
                bool red = gl != 0 && mask != null && _texInfo.TryGetValue(mask, out var ti) && ti.RedMask;
                if (EyeLayers.Of(mat, gl != 0, red) == EyeLayer.Shadow) { matEye[i] = EyeLayer.Shadow; matTex[i] = mask; matGl[i] = gl; }
            }
            else matEye[i] = EyeLayers.Of(mat, false, false);
            anyEye |= matEye[i] != EyeLayer.None;
        }
        prog.Int("uEyeLayer", 0);
        if (_matExtra.Length < m.Materials.Count) _matExtra = new (int, int)[m.Materials.Count];
        var extra = _matExtra;
        Array.Clear(extra);
        if (mapped && _maps == PreviewMaps.All)
            for (int i = 0; i < m.Materials.Count; i++)
            {
                var mat = m.Materials[i];
                if (mat.Shading.Skin) extra[i].Lut = Texture(mat.Textures.GetValueOrDefault("_slt0"));
                if (mat.Shading.Emits && !mat.Shading.ExpressionEmission && !mat.Shading.Skin) extra[i].Glow = Texture(mat.Textures.GetValueOrDefault("_ec0"));
            }
        bool mirrored = world.GetDeterminant() < 0;   // a mirrored placement turns the winding around

        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, g.BoneTexture);

        // hidden-bone lookup: the character's as set, worn gear and attachments their own files' defaults
        IReadOnlySet<string> hiddenBones = character ? HiddenBones : g.DefaultHidden;
        bool anyHidden = hiddenBones.Count > 0;
        if (anyHidden)
        {
            if (_hiddenScratch.Length < m.Bones.Count) _hiddenScratch = new bool[m.Bones.Count];
            for (int i = 0; i < m.Bones.Count; i++)   // a bone is hidden when it or any ancestor is listed (parents precede children)
            {
                int p = m.Bones[i].Parent;
                _hiddenScratch[i] = hiddenBones.Contains(m.Bones[i].Name) || (p >= 0 && p < i && _hiddenScratch[p]);
            }
        }

        // opaque (and everything else) first, then the eye overlays over the iris: shadow, then cornea; blended, no depth write
        // see-through parts that aren't eye layers come last, furthest first, without writing depth
        bool SeeThrough(int i) => m.Meshes[i].Material is var k and >= 0 && k < m.Materials.Count && m.Materials[k].Translucent && matEye[k] == EyeLayer.None;
        var order = _order;
        order.Clear();
        for (int i = 0; i < g.Meshes.Length; i++) if (!SeeThrough(i)) order.Add(i);
        int solid = order.Count;
        if (!wireOverlay && solid < g.Meshes.Length)
        {
            var eye = Camera.Eye;
            float Away(int i)
            {
                var p = m.Meshes[i].Positions;
                if (p.Length == 0) return 0;
                var sum = Vector3.Zero;
                foreach (var v in p) sum += v;
                return Vector3.DistanceSquared(Vector3.Transform(sum / p.Length, world), eye);
            }
            order.AddRange(Enumerable.Range(0, g.Meshes.Length).Where(SeeThrough).OrderByDescending(Away));
        }
        else order.AddRange(Enumerable.Range(0, g.Meshes.Length).Where(SeeThrough));
        prog.Int("uBlend", 0);
        for (int pass = 0; pass < (anyEye ? EyeLayers.Passes.Length : 1); pass++)
        {
        if (pass > 0)
        {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.DepthMask(false);
            prog.Int("uEyeLayer", EyeLayers.Passes[pass].Shader);
            prog.Vec3("uShadowColour", EyeLayers.ShadowColour);
            prog.Float("uShadowStrength", EyeLayers.ShadowStrength);
        }
        for (int n = 0; n < order.Count; n++)
        {
            int i = order[n];
            if (pass == 0 && !wireOverlay && n == solid)
            {
                GL.Enable(EnableCap.Blend);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                GL.DepthMask(false);
                prog.Int("uBlend", 1);
            }
            var pm = m.Meshes[i];
            var gm = g.Meshes[i];
            if ((pm.Material >= 0 && pm.Material < m.Materials.Count ? matEye[pm.Material] : EyeLayer.None) != EyeLayers.Passes[pass].Layer) continue;
            if (!pm.Visible || gm.IndexCount == 0 || (HiddenParts.Count > 0 && HiddenParts.Contains(pm.Name))) continue;
            if (hiddenMaterials is { Count: > 0 } && pm.Material >= 0 && pm.Material < m.Materials.Count && hiddenMaterials.Contains(m.Materials[pm.Material].Name)) continue;
            if (anyHidden && gm.TopBones.Length > 0)
            {
                bool all = true;
                foreach (var b in gm.TopBones) if (b < 0 || b >= _hiddenScratch.Length || !_hiddenScratch[b]) { all = false; break; }
                if (all) continue;
            }
            if (pass > 0 && mapped && _maps != PreviewMaps.All) continue;   // a map by itself: nothing drawn over it
            if (!wireOverlay)
            {
                int mi = pm.Material;
                string matName = mi >= 0 && mi < m.Materials.Count ? m.Materials[mi].Name : pm.Name;
                int tex = mi >= 0 && mi < m.Materials.Count ? matGl[mi] : 0;
                var pmat = mi >= 0 && mi < m.Materials.Count ? m.Materials[mi] : null;
                // base colour and transparency: one rule with the glTF export and the import (MaterialLook)
                var constant = Textured && pmat != null ? MaterialLook.ConstantColour(pmat, tex != 0) : null;
                if (constant is { } ca) { prog.Vec3("uTint", ca); tex = 0; }
                else prog.Vec3("uTint", Tint(matName));
                prog.Int("uUseTex", tex != 0 ? 1 : 0);
                prog.Float("uAlphaRef", MaterialLook.DiscardBelow(pmat));
                prog.Int("uVertexColour", _vcol && gm.HasColours && pmat is { VertexColours: true } ? 1 : 0);
                if (pass == 1) prog.Int("uMaskSrgb", matTex[mi] is { } mt && _texInfo.TryGetValue(mt, out var mi2) && mi2.Srgb ? 1 : 0);
                var maps = pmat != null ? _matMaps[mi] : default;
                prog.Int("uHas", maps.Has);
                var look = mapped && _maps == PreviewMaps.All && pmat != null ? pmat.Shading : null;
                var (lut, glow) = look != null ? extra[mi] : default;
                prog.Int("uShading", (lut != 0 ? 1 : 0) | (glow != 0 ? 2 : 0) | (look is { Hard: true } ? 4 : 0));
                prog.Float("uGlow", look?.EmissionStrength ?? 0);
                prog.Vec3("uScatter", look?.Scatter ?? Vector3.Zero);
                prog.Vec3("uTransmission", look?.Transmission ?? Vector3.Zero);
                if (lut != 0) { GL.ActiveTexture(TextureUnit.Texture5); GL.BindTexture(TextureTarget.Texture2D, lut); }
                if (glow != 0) { GL.ActiveTexture(TextureUnit.Texture4); GL.BindTexture(TextureTarget.Texture2D, glow); }
                var lit = pmat != null ? MaterialMaps.WithThePicture(pmat) : null;
                if (maps.Normal != 0) { GL.ActiveTexture(TextureUnit.Texture2); GL.BindTexture(TextureTarget.Texture2D, maps.Normal); BindEdges(2, lit, MaterialMaps.Sampler(lit!, "n")); }
                if (maps.Surface != 0) { GL.ActiveTexture(TextureUnit.Texture3); GL.BindTexture(TextureTarget.Texture2D, maps.Surface); BindEdges(3, lit, MaterialMaps.Sampler(lit!, "ao") ?? MaterialMaps.Sampler(lit!, "rgh") ?? MaterialMaps.Sampler(lit!, "mt")); }
                GL.ActiveTexture(TextureUnit.Texture1);
                GL.BindTexture(TextureTarget.Texture2D, tex);
                BindEdges(1, pmat, pmat != null && !EyeLayers.IsEyeName(pmat.RuleName) ? MaterialMaps.PictureSampler(pmat) : null);   // an eye's picture is made of three
            }
            if (!wireOverlay) Cull(pm.Material >= 0 && pm.Material < m.Materials.Count ? m.Materials[pm.Material].Faces : DrawnFaces.Both, mirrored);
            GL.BindVertexArray(gm.Vao);
            var (count, offset) = gm.Lod(_lod);
            if (count > 0) GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, offset);
        }
        if (pass == 0 && !wireOverlay && solid < order.Count)
        {
            GL.Disable(EnableCap.Blend);
            GL.DepthMask(true);
            prog.Int("uBlend", 0);
        }
        }
        if (anyEye)
        {
            GL.Disable(EnableCap.Blend);
            GL.DepthMask(true);
            prog.Int("uEyeLayer", 0);
        }
        for (int unit = 1; unit <= 3; unit++) GL.BindSampler(unit, 0);
        // the grid, shadow, skeleton and lasso are drawn with no culling, as they always were
        GL.Disable(EnableCap.CullFace);
        GL.FrontFace(FrontFaceDirection.Ccw);
        GL.CullFace(TriangleFace.Back);
        GL.ActiveTexture(TextureUnit.Texture0);
    }

    PreviewLight _lighting;
    /// The light the model stands in (the L key goes round them). All but the usual one stay put as the camera turns.
    [System.ComponentModel.DefaultValue(PreviewLight.Follows)] public PreviewLight Lighting { get => _lighting; set { if (_lighting == value) return; _lighting = value; Invalidate(); LightingChanged?.Invoke(this, EventArgs.Empty); } }
    public event EventHandler? LightingChanged;

    bool _bothSides;
    /// Draws every surface from both sides, whatever its material says. Off: the preview draws what the game draws.
    [System.ComponentModel.DefaultValue(false)] public bool BothSides { get => _bothSides; set { if (_bothSides == value) return; _bothSides = value; Invalidate(); } }

    void Cull(DrawnFaces faces, bool mirrored)
    {
        if (_bothSides || faces == DrawnFaces.Both) { GL.Disable(EnableCap.CullFace); return; }
        GL.Enable(EnableCap.CullFace);
        GL.FrontFace(mirrored ? FrontFaceDirection.Cw : FrontFaceDirection.Ccw);
        GL.CullFace(faces switch { DrawnFaces.Front => TriangleFace.Back, DrawnFaces.Back => TriangleFace.Front, _ => TriangleFace.FrontAndBack });
    }

    string?[] _matTex = []; int[] _matGl = []; EyeLayer[] _matEye = []; (int Normal, int Surface, int Has)[] _matMaps = [];   // per-frame scratch (one allocation per model size, not per frame)

    readonly List<float> _lines = new(4096);

    void AddVert(Vector3 p, Vector4 c) { _lines.Add(p.X); _lines.Add(p.Y); _lines.Add(p.Z); _lines.Add(c.X); _lines.Add(c.Y); _lines.Add(c.Z); _lines.Add(c.W); }

    int FlushLines()
    {
        int n = _lines.Count / 7;
        GL.BindVertexArray(_lineVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _lineVbo);
        var span = CollectionsMarshal.AsSpan(_lines);
        GL.BufferData(BufferTarget.ArrayBuffer, span.Length * 4, span.ToArray(), BufferUsageHint.StreamDraw);
        _lines.Clear();
        return n;
    }

    void DrawGrid(Matrix4x4 vp)
    {
        float r = Camera.SceneRadius;
        float step = MathF.Pow(10, MathF.Floor(MathF.Log10(MathF.Max(r, 1e-3f) / 2f)));
        if (r / step > 12) step *= 5; else if (r / step > 6) step *= 2;
        int half = 10;
        float ext = step * half;
        var minor = new Vector4(0.5f, 0.5f, 0.55f, 0.35f);
        for (int i = -half; i <= half; i++)
        {
            float o = i * step;
            var cx = i == 0 ? new Vector4(0.30f, 0.45f, 0.95f, 0.8f) : minor;   // Z axis (x = 0) blue
            var cz = i == 0 ? new Vector4(0.95f, 0.30f, 0.30f, 0.8f) : minor;   // X axis (z = 0) red
            AddVert(new Vector3(o, 0, -ext), cx); AddVert(new Vector3(o, 0, ext), cx);
            AddVert(new Vector3(-ext, 0, o), cz); AddVert(new Vector3(ext, 0, o), cz);
        }
        int n = FlushLines();
        _lineProg!.Use();
        _lineProg.Mat("uViewProj", vp);
        _lineProg.Int("uRound", 0);
        _lineProg.Float("uPointSize", 1);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.DrawArrays(PrimitiveType.Lines, 0, n);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    void DrawSkeleton(PreviewModel model, Matrix4x4 vp)
    {
        var lineCol = new Vector4(1f, 0.85f, 0.25f, 1f);
        var hidCol = new Vector4(0.5f, 0.5f, 0.5f, 0.8f);
        int nb = Math.Min(model.Bones.Count, _world.Length);
        for (int i = 0; i < nb; i++)
        {
            int p = model.Bones[i].Parent;
            if (p < 0 || p >= nb) continue;
            var c = HiddenBones.Contains(model.Bones[i].Name) ? hidCol : lineCol;
            AddVert(_world[p].Translation, c); AddVert(_world[i].Translation, c);
        }
        int lineVerts = _lines.Count / 7;
        var jointCol = new Vector4(0.25f, 0.9f, 1f, 1f);
        for (int i = 0; i < nb; i++) if (!_selected.Contains(i) && (i >= _offered.Length || _offered[i])) AddVert(_world[i].Translation, HiddenBones.Contains(model.Bones[i].Name) ? hidCol : jointCol);
        int plain = _lines.Count / 7;
        // selected joints, larger: orange when a move applies to every frame, magenta when to this frame only
        var selCol = EditFrame != null ? new Vector4(1f, 0.3f, 0.9f, 1f) : new Vector4(1f, 0.55f, 0.1f, 1f);
        foreach (int i in _selected) if (i < nb) AddVert(_world[i].Translation, selCol);
        int total = FlushLines();

        _lineProg!.Use();
        _lineProg.Mat("uViewProj", vp);
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.ProgramPointSize);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _lineProg.Int("uRound", 0);
        GL.DrawArrays(PrimitiveType.Lines, 0, lineVerts);
        _lineProg.Int("uRound", 1);
        _lineProg.Float("uPointSize", 6f);
        GL.DrawArrays(PrimitiveType.Points, lineVerts, plain - lineVerts);
        if (total > plain) { _lineProg.Float("uPointSize", 10f); GL.DrawArrays(PrimitiveType.Points, plain, total - plain); }
        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.ProgramPointSize);
        GL.Enable(EnableCap.DepthTest);
    }

    /// Renders the current view offscreen at an explicit size and returns RGBA8, top row first.
    public byte[] CaptureRgba(int width, int height, out int w, out int h)
    {
        w = Math.Max(width, 1); h = Math.Max(height, 1);
        if (!IsHandleCreated || IsDisposed || ContextFailed) return new byte[w * h * 4];
        MakeCurrent();
        if (!EnsureGl()) return new byte[w * h * 4];
        BeforeRender?.Invoke(this, EventArgs.Empty);

        GL.GetInteger(GetPName.MaxSamples, out int maxSamples);
        int samples = Math.Clamp(maxSamples, 0, 4);
        int msFbo = GL.GenFramebuffer(), color = GL.GenRenderbuffer(), depth = GL.GenRenderbuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, msFbo);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, color);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples, RenderbufferStorage.Rgba8, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, color);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, depth);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples, RenderbufferStorage.Depth24Stencil8, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, depth);

        int resFbo = GL.GenFramebuffer(), resColor = GL.GenRenderbuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, resFbo);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, resColor);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Rgba8, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, resColor);

        var px = new byte[w * h * 4];
        try
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, msFbo);
            Draw(w, h);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, msFbo);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, resFbo);
            GL.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, resFbo);
            GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
            GL.ReadPixels(0, 0, w, h, PixelFormat.Rgba, PixelType.UnsignedByte, px);
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            GL.DeleteFramebuffer(msFbo); GL.DeleteFramebuffer(resFbo);
            GL.DeleteRenderbuffer(color); GL.DeleteRenderbuffer(depth); GL.DeleteRenderbuffer(resColor);
        }
        // flip to top-row-first
        int stride = w * 4;
        var row = new byte[stride];
        for (int y = 0; y < h / 2; y++)
        {
            var a = px.AsSpan(y * stride, stride); var b = px.AsSpan((h - 1 - y) * stride, stride);
            a.CopyTo(row); b.CopyTo(a); row.CopyTo(b);
        }
        return px;
    }

    public void SavePng(string path, int width, int height)
    {
        var rgba = CaptureRgba(width, height, out int w, out int h);
        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int s = (y * w + x) * 4, d = x * 4;
                    bgra[d] = rgba[s + 2]; bgra[d + 1] = rgba[s + 1]; bgra[d + 2] = rgba[s]; bgra[d + 3] = 255;
                }
                Marshal.Copy(bgra, 0, data.Scan0 + y * data.Stride, bgra.Length);
            }
        }
        finally { bmp.UnlockBits(data); }
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    // ----- teardown -----------------------------------------------------------------------------------------------

    void ReleaseGl()
    {
        if (!_glReady && _gpu.Count == 0 && _texCache.Count == 0) return;
        try
        {
            if (IsHandleCreated) MakeCurrent();
            foreach (var g in _gpu.Values) g.Dispose();
            foreach (var t in _texCache.Values) if (t != 0) GL.DeleteTexture(t);
            ReleaseEdges();
            _meshProg?.Dispose(); _lineProg?.Dispose(); _bgProg?.Dispose(); _vigProg?.Dispose(); _shadowProg?.Dispose();
            if (_emptyVao != 0) GL.DeleteVertexArray(_emptyVao);
            if (_lineVao != 0) GL.DeleteVertexArray(_lineVao);
            if (_lineVbo != 0) GL.DeleteBuffer(_lineVbo);
        }
        catch (Exception ex) { Debug.WriteLine("ModelViewport release: " + ex.Message); }
        _gpu.Clear(); _texCache.Clear(); _texInfo.Clear(); _edgeSamplers.Clear();
        _meshProg = _lineProg = _bgProg = _vigProg = _shadowProg = null;
        _emptyVao = _lineVao = _lineVbo = 0;
        _glReady = false; _glFailed = false; _uploadedFor = null; _skinDirty = true;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ReleaseGl();   // the context dies with the handle; recreated lazily if the handle comes back
        base.OnHandleDestroyed(e);
        UpdatePump();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Animate = false;
            _pulse?.Dispose();
            ReleaseGl();
        }
        base.Dispose(disposing);
    }
}

/// Viewport background style.
public enum ViewportBackground
{
    /// Vertical gradient derived from ModelViewport.GradientColor.
    Gradient,
    /// Game-menu oval vignette (VignetteCenter/Edge/Rim/Outside).
    Vignette,
}

/// Takes a mouse press or move before the viewport does (true: it was this one's).
public interface IMouseFirst
{
    bool Down(Control from, MouseEventArgs e);
    bool Move(Control from, MouseEventArgs e);
    void Up();
}
