using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    internal enum PlacementHit
    {
        None,
        MoveXPos,
        MoveYPos,
        MoveZPos,
        RotateRight,
        RotateLeft,
        TiltUp,
        TiltDown
    }

    /// <summary>
    /// Compact lower-right floating placement gizmo: no frame or backdrop, a live miniature of
    /// the model seen from the player's actual world position relative to the model centre,
    /// three single-headed move arrows from the pivot (click = 1 voxel, drag along the arrow,
    /// wheel over the arrow), a horizontal Y orbit and a projected vertical X orbit, each with a
    /// near/front arc and two direction arrows that also drag in 90-degree increments. The preview
    /// texture keeps the projection depth/up axes and is mirrored horizontally when drawn so world
    /// +X (east) is on screen right and the world axes match the mirrored miniature. All logical
    /// coordinates below are relative to the 240x240 reference panel and are scaled by the live
    /// GUI scale when drawing and hit-testing.
    /// </summary>
    public class PlacementHud : HudElement
    {
        internal const double PanelW = 240;
        internal const double PanelH = 240;
        internal const double CenterX = 120;
        internal const double CenterY = 120;

        internal const double AxisLength = 98;
        internal const double AxisHitStart = 5;
        internal const double AxisHitHalf = 12;
        internal const double AxisHitEnd = AxisLength + 1;
        private const double CenterDotRadius = 5;
        private const double ShaftHalf = 3;
        private const double HeadHalf = 8;
        internal const double HeadLength = 18;
        internal const double AxisStableBlend = 0.30;
        internal const double AxisMinSeparation = 24 * Math.PI / 180.0;
        internal const double AxisSlewPerFrame = 10 * Math.PI / 180.0;
        private const double AxisStaggerGap = 12 * Math.PI / 180.0;
        private static readonly double[] AxisStaggerLengths =
            { AxisLength, AxisLength - 12, AxisLength - 24 };

        internal const double HoopRx = 68;
        internal const double HoopMinSlope = 0.19;
        internal const double HoopMaxSlope = 0.86;
        internal const double HoopArrowAngle = 55 * Math.PI / 180.0;
        internal const double HoopArrowLength = 15;
        private const double HoopArrowHalf = 6.5;
        internal const double HoopHitBand = 8;
        internal const double HoopArrowHit = 13.5;

        // Projected vertical X orbit (world YZ circle): same visual language as the Y orbit.
        internal const double TiltOrbitRadius = 72;
        internal const double TiltMinSlope = 0.20;
        internal const double TiltMaxSlope = 0.86;
        internal const double TiltArrowAngle = 55 * Math.PI / 180.0;
        internal const double TiltArrowLength = 15;
        private const double TiltArrowHalf = 6.5;
        internal const double TiltHitBand = 8;
        internal const double TiltArrowHit = 13.5;

        internal const int MoveStepVoxels = 1;
        private const double OrbitStepAngle = Math.PI / 2;
        private const double DragClickSlop = 4;

        internal const double PreviewSize = 132;
        private const int PreviewTexSize = 128;

        // Drawn view angles are quantised so camera movement only repaints when it is visible.
        private const double ViewAngleStep = 2.0 * Math.PI / 180.0;
        private const double PreviewRegenYaw = 10.0 * Math.PI / 180.0;
        private const double PreviewRegenPitch = 8.0 * Math.PI / 180.0;
        private const long PreviewRegenIntervalMs = 250;
        private const double DragStepPx = 16;

        private static readonly int[][] AxisColors =
        {
            new[] { 127, 234, 192 }, // X
            new[] { 134, 202, 255 }, // Y
            new[] { 199, 162, 255 }  // Z
        };

        // Fixed perpendicular world biases used only near edge-on projections so the screen
        // direction stays continuous through zero length instead of snapping to a diagonal.
        private static readonly double[][] AxisBiases =
        {
            new[] { 0.0, 0.7071067811865476, 0.7071067811865476 },
            new[] { -0.7071067811865476, 0.0, -0.7071067811865476 },
            new[] { -0.7071067811865476, -0.7071067811865476, 0.0 }
        };

        public Action<int, int, int> OnMove;
        public Action<int> OnRotateY;
        /// <summary>+1 = tiltUp (storage X-CW), -1 = tiltDown (storage X-CCW).</summary>
        public Action<int> OnRotateX;
        /// <summary>World-block displacement not yet materialised in storage while a translation
        /// is pending; subtracted from the camera-to-centre vector so the HUD keeps the live view.
        /// Null when storage bounds are current.</summary>
        public Func<Vec3d> PendingDisplacement;

        private VoxelsStorage storage;
        private bool visible;
        private PlacementHit hover = PlacementHit.None;
        private ElementBounds panelBounds;

        private double viewYaw = SceneProjection.DefaultPreviewYaw;
        private double viewPitch = SceneProjection.DefaultPreviewPitch;

        private LoadedTexture overlayTexture;
        private int overlayW, overlayH;
        private PlacementHit overlayHover = PlacementHit.None;
        private double overlayScale = -1;
        private double overlayYaw = 999, overlayPitch = 999;
        private PlacementHit overlayCapture = PlacementHit.None;
        private int overlayAxisRevision = -1;

        private readonly double[] axisDisplayAngles = new double[3];
        private readonly double[] axisDisplayUx = { 1, 0, 0 };
        private readonly double[] axisDisplayUy = { 0, 1, 0 };
        private readonly double[] axisDisplayDepth = new double[3];
        private readonly double[] axisDisplayTip = { AxisLength, AxisLength, AxisLength };
        private bool axisDisplayReady;
        private int axisDisplayRevision;

        private LoadedTexture backTexture;
        private int backW, backH;
        private double backScale = -1;
        private double backYaw = 999, backPitch = 999;
        private PlacementHit backCapture = PlacementHit.None;

        private LoadedTexture previewTexture;
        private VoxelsStorage previewStorage;
        private int previewVersion = -1;
        private double previewYaw = 999, previewPitch = 999;
        private long previewMs;

        private PlacementHit dragHit = PlacementHit.None;
        private PlacementHit pressedHit = PlacementHit.None;
        private int dragAxis = -1;
        private double dragStartX, dragStartY, dragUx, dragUy, dragLastAlong, dragLeft;
        private double dragOrbitPrev, dragOrbitAccum;
        private bool dragMoved;

        public PlacementHud(ICoreClientAPI capi) : base(capi) { }

        public bool IsShown => visible;
        internal PlacementHit Hover => hover;
        internal double ViewYaw => viewYaw;
        internal double ViewPitch => viewPitch;

        public void Show(VoxelsStorage target)
        {
            if (target == null) { Hide(); return; }
            bool changed = !ReferenceEquals(storage, target);
            storage = target;
            if (changed)
            {
                hover = PlacementHit.None;
                CancelDrag();
                DisposePreview();
                ResetAxisDisplay();
            }
            visible = true;
            if (panelBounds == null) ComposeHud();
            if (!IsOpened()) TryOpen();
        }

        public void Hide()
        {
            if (!visible && !IsOpened()) return;
            visible = false;
            hover = PlacementHit.None;
            CancelDrag();
            storage = null;
            DisposePreview();
            ResetAxisDisplay();
            TryClose();
        }

        private void ComposeHud()
        {
            try
            {
                var dialogBounds = ElementStdBounds.AutosizedMainDialog
                    .WithAlignment(EnumDialogArea.RightBottom)
                    .WithFixedOffset(-24, -24);
                panelBounds = ElementBounds.Fixed(0, 0, PanelW, PanelH);
                var compo = capi.Gui
                    .CreateCompo("autochisel_placement_hud", dialogBounds)
                    .AddStaticCustomDraw(panelBounds, DrawPanelBg)
                    .Compose();
                Composers["autochisel_placement_hud"] = compo;
            }
            catch (Exception e)
            {
                panelBounds = null;
                capi.Logger?.Warning("[AutoChisel] Placement HUD compose failed: " + e);
            }
        }

        // The gizmo floats without a frame or backdrop; the element only anchors panelBounds.
        private void DrawPanelBg(Context ctx, ImageSurface surface, ElementBounds bounds) { }

        // --- View geometry (player/camera relative) ---

        /// <summary>SceneProjection yaw/pitch for a camera offset (camera - model base centre, world block
        /// units) so previews and the gizmo share the in-world view direction.</summary>
        internal static void ComputeViewAngles(double dx, double dy, double dz, out double yaw, out double pitch)
        {
            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (len < 1e-6)
            {
                yaw = SceneProjection.DefaultPreviewYaw;
                pitch = SceneProjection.DefaultPreviewPitch;
                return;
            }
            yaw = Math.Atan2(-dx, -dz);
            pitch = Math.Asin(Math.Clamp(-dy / len, -1.0, 1.0));
        }

        /// <summary>Aim at the base so tall models at player level are not viewed from underneath.
        /// Returns true when the quantised view changed.</summary>
        internal bool UpdateView()
        {
            if (capi == null || storage == null) return false;
            var entity = capi.World?.Player?.Entity;
            Vec3d cam = entity?.CameraPos;
            if (cam == null) return false;
            SceneBounds bounds = SceneBounds.FromStorage(storage);
            if (!bounds.Valid) return false;
            Vec3d pending = PendingDisplacement?.Invoke();
            double pendingX = pending?.X ?? 0, pendingY = pending?.Y ?? 0, pendingZ = pending?.Z ?? 0;
            ComputeViewAngles(cam.X - (bounds.CenterX / 16.0 + pendingX),
                cam.Y - (bounds.MinY / 16.0 + pendingY),
                cam.Z - (bounds.CenterZ / 16.0 + pendingZ), out double yaw, out double pitch);
            yaw = Math.Round(yaw / ViewAngleStep) * ViewAngleStep;
            pitch = Math.Round(pitch / ViewAngleStep) * ViewAngleStep;
            if (Math.Abs(yaw - viewYaw) < 1e-6 && Math.Abs(pitch - viewPitch) < 1e-6) return false;
            viewYaw = yaw;
            viewPitch = pitch;
            return true;
        }

        /// <summary>Pins the drawn view (used by tests and as a no-camera fallback).</summary>
        internal void SetViewAngles(double yaw, double pitch)
        {
            viewYaw = yaw;
            viewPitch = pitch;
        }

        /// <summary>Unit screen directions (+x right, +y down) of world +X/+Y/+Z as seen from the
        /// given view. SceneProjection gives correct up/depth but left-right mirrored x, so axis x
        /// is negated to match the horizontally mirrored miniature. The true projected direction is
        /// kept exactly outside a narrow edge-on cone; inside it, a smooth perpendicular world bias
        /// takes over so the arrow direction turns continuously through zero projected length.
        /// Same-direction crowds are then separated by the smallest angle needed (never pushing
        /// antiparallel arrows, which do not overlap on screen).</summary>
        internal static void GetAxisDirections(double yaw, double pitch, double[] ux, double[] uy, double[] depth)
        {
            var projection = SceneProjection.Create(0, 0, 0, 1, 1, 1, yaw, pitch);
            double[] angles = new double[3];
            for (int a = 0; a < 3; a++)
            {
                double ax = a == 0 ? 1 : 0, ay = a == 1 ? 1 : 0, az = a == 2 ? 1 : 0;
                projection.RotateVector(ax, ay, az, out double x, out double y, out double z);
                double rawX = -x, rawY = -y;
                depth[a] = z;
                double len = Math.Sqrt(rawX * rawX + rawY * rawY);

                double[] bias = AxisBiases[a];
                projection.RotateVector(bias[0], bias[1], bias[2], out double bx, out double by, out _);
                double bxRaw = -bx, byRaw = -by;
                double biasAngle = Math.Atan2(byRaw, bxRaw);
                double trueAngle = len > 1e-12 ? Math.Atan2(rawY, rawX) : biasAngle;
                double blend = Smooth01(len / AxisStableBlend);
                angles[a] = biasAngle + AngleDelta(trueAngle, biasAngle) * blend;
            }

            // Rotate crowded pairs apart symmetrically by just the deficit to the minimum angle;
            // the push fades continuously to zero at the boundary, so crossing it cannot jump.
            for (int pass = 0; pass < 12; pass++)
            {
                bool adjusted = false;
                for (int a = 0; a < 3; a++)
                    for (int b = a + 1; b < 3; b++)
                    {
                        double diff = AngleDelta(angles[b], angles[a]);
                        double gap = Math.Abs(diff);
                        if (gap >= AxisMinSeparation) continue;
                        double sign = gap < 1e-7 || diff >= 0 ? 1.0 : -1.0;
                        double push = (AxisMinSeparation - gap) * 0.5;
                        angles[a] -= sign * push;
                        angles[b] += sign * push;
                        adjusted = true;
                    }
                if (!adjusted) break;
            }
            for (int a = 0; a < 3; a++)
            {
                ux[a] = Math.Cos(angles[a]);
                uy[a] = Math.Sin(angles[a]);
            }
        }

        private static double Smooth01(double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            return t * t * (3 - 2 * t);
        }

        /// <summary>Snaps the displayed axis state to the exact projected target for the
        /// current view. Rendering, hit testing and drag capture all read this state.</summary>
        internal void SnapAxisDisplay()
        {
            double[] ux = new double[3], uy = new double[3], depth = new double[3];
            GetAxisDirections(viewYaw, viewPitch, ux, uy, depth);
            for (int a = 0; a < 3; a++) axisDisplayAngles[a] = Math.Atan2(uy[a], ux[a]);
            axisDisplayReady = true;
            RefreshAxisDisplay(depth);
            axisDisplayRevision++;
        }

        /// <summary>Advances the displayed axis angles toward the target by at most
        /// AxisSlewPerFrame for one rendered frame. Frozen while a handle is captured or
        /// the pointer is over the gizmo. Returns true when the displayed state changed.</summary>
        internal bool TickAxisDisplay()
        {
            if (!visible || storage == null) return false;
            if (!axisDisplayReady)
            {
                SnapAxisDisplay();
                return true;
            }
            if (CaptureHit != PlacementHit.None || IsPointerInGizmo()) return false;
            double[] tux = new double[3], tuy = new double[3], tDepth = new double[3];
            GetAxisDirections(viewYaw, viewPitch, tux, tuy, tDepth);
            bool changed = false;
            for (int a = 0; a < 3; a++)
            {
                double target = Math.Atan2(tuy[a], tux[a]);
                double delta = AngleDelta(target, axisDisplayAngles[a]);
                double next = Math.Abs(delta) <= AxisSlewPerFrame
                    ? target
                    : axisDisplayAngles[a] + Math.Sign(delta) * AxisSlewPerFrame;
                if (next != axisDisplayAngles[a]) changed = true;
                axisDisplayAngles[a] = next;
            }
            if (!changed) return false;
            RefreshAxisDisplay(tDepth);
            axisDisplayRevision++;
            return true;
        }

        internal void GetDisplayedAxes(double[] ux, double[] uy, double[] depth, double[] tipLengths)
        {
            EnsureAxisDisplayReady();
            for (int a = 0; a < 3; a++)
            {
                ux[a] = axisDisplayUx[a];
                uy[a] = axisDisplayUy[a];
                depth[a] = axisDisplayDepth[a];
                tipLengths[a] = axisDisplayTip[a];
            }
        }

        private void EnsureAxisDisplayReady()
        {
            if (!axisDisplayReady) SnapAxisDisplay();
        }

        // Near-collinear arrows are also a transient occurrence while one slew crosses another;
        // shortening the trailing tip slots keeps each arrowhead independently hittable.
        private void RefreshAxisDisplay(double[] targetDepth)
        {
            for (int a = 0; a < 3; a++)
            {
                axisDisplayUx[a] = Math.Cos(axisDisplayAngles[a]);
                axisDisplayUy[a] = Math.Sin(axisDisplayAngles[a]);
                axisDisplayDepth[a] = targetDepth[a];
            }
            for (int a = 0; a < 3; a++)
            {
                double crowd = 0;
                for (int b = 0; b < 3; b++)
                {
                    if (b == a) continue;
                    double gap = Math.Abs(AngleDelta(axisDisplayAngles[a], axisDisplayAngles[b]));
                    if (gap < AxisStaggerGap)
                        crowd = Math.Max(crowd, Smooth01(1.0 - gap / AxisStaggerGap));
                }
                axisDisplayTip[a] = AxisLength - (AxisLength - AxisStaggerLengths[a]) * crowd;
            }
        }

        private void ResetAxisDisplay()
        {
            for (int a = 0; a < 3; a++)
            {
                axisDisplayAngles[a] = 0;
                axisDisplayUx[a] = 1;
                axisDisplayUy[a] = 0;
                axisDisplayDepth[a] = 0;
                axisDisplayTip[a] = AxisLength;
            }
            axisDisplayReady = false;
            axisDisplayRevision++;
        }

        /// <summary>Screen ellipse of the horizontal Y ring around the pivot: x = rx cos(phi),
        /// y = ry sin(phi). ry keeps its sign (camera above = negative) and never collapses to
        /// zero, so the ring stays visible and clickable when the camera is level with the model.</summary>
        internal static void GetHoopShape(double yaw, double pitch, out double rx, out double ry)
        {
            double sine = Math.Sin(pitch);
            double sign = sine > 0 ? 1.0 : -1.0;
            double mag = Math.Clamp(Math.Abs(sine), HoopMinSlope, HoopMaxSlope);
            rx = HoopRx;
            ry = sign * HoopRx * mag;
        }

        /// <summary>Arrowhead tip and unit pointing direction on the camera-near half of the ring,
        /// relative to the pivot. On the mirrored miniature the screen-right half (increasing phi)
        /// is storage Y-CW (RotateLeft, OnRotateY(+1)); the screen-left half (decreasing phi) is
        /// storage Y-CCW (RotateRight, OnRotateY(-1)). sign +1 = RotateRight (left),
        /// -1 = RotateLeft (right).</summary>
        internal static void GetHoopArrow(double yaw, double pitch, int sign,
            out double tipX, out double tipY, out double dirX, out double dirY)
        {
            GetHoopShape(yaw, pitch, out double rx, out double ry);
            double side = sign >= 0 ? -1.0 : 1.0;
            double phi = -Math.PI / 2 + side * HoopArrowAngle;
            tipX = rx * Math.Cos(phi);
            tipY = ry * Math.Sin(phi);
            double tx = -rx * Math.Sin(phi);
            double ty = ry * Math.Cos(phi);
            double len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-6) len = 1;
            dirX = side * tx / len;
            dirY = side * ty / len;
        }

        /// <summary>Stable screen ellipse basis and minor/major slope of the projected vertical
        /// X orbit (the world YZ circle). e1 is the major direction, e2 = rotate90(e1), and slope
        /// is the unsigned clamped minor/major ratio. Clamping keeps the orbit visible edge-on
        /// while keeping the ellipse orientation continuous through collinear camera views.</summary>
        internal static void GetTiltShape(double yaw, double pitch,
            out double e1x, out double e1y, out double e2x, out double e2y, out double slope)
        {
            double sy = Math.Sin(yaw), cy = Math.Cos(yaw);
            double sp = Math.Sin(pitch), cp = Math.Cos(pitch);
            double m = sy * cp;
            slope = Math.Clamp(Math.Abs(m), TiltMinSlope, TiltMaxSlope);

            double vx = sy * sp, vy = cy;
            double vlen = Math.Sqrt(vx * vx + vy * vy);
            double fallbackY = cp >= 0 ? -1.0 : 1.0;
            double w = Smooth01((vlen - 0.15) / 0.20);
            double ax = w * (vlen > 1e-9 ? vx / vlen : 0.0);
            double ay = w * (vlen > 1e-9 ? vy / vlen : 0.0) + (1 - w) * fallbackY;
            double alen = Math.Sqrt(ax * ax + ay * ay);
            if (alen < 1e-9) { ax = 0; ay = -1; alen = 1; }
            e1x = ax / alen;
            e1y = ay / alen;
            e2x = -e1y;
            e2y = e1x;
        }

        /// <summary>Point on the projected vertical X orbit relative to the pivot. theta is the
        /// ellipse parameter (radians); the camera-near half is theta in (0, pi), with the front
        /// centre at pi/2. depth is a sign-compatible near/far value (smaller = nearer).</summary>
        internal static void GetTiltOrbitPoint(double yaw, double pitch, double theta,
            out double x, out double y, out double depth)
        {
            GetTiltShape(yaw, pitch, out double e1x, out double e1y, out double e2x, out double e2y,
                out double slope);
            double c = Math.Cos(theta), s = Math.Sin(theta);
            x = TiltOrbitRadius * (e1x * c + e2x * slope * s);
            y = TiltOrbitRadius * (e1y * c + e2y * slope * s);
            depth = -Math.Sin(theta);
        }

        /// <summary>Tangent of the projected X orbit in the direction of increasing theta.</summary>
        private static void GetTiltOrbitDerivative(double e1x, double e1y, double e2x, double e2y,
            double slope, double theta, out double dirX, out double dirY)
        {
            double c = Math.Cos(theta), s = Math.Sin(theta);
            double dx = -e1x * s + e2x * slope * c;
            double dy = -e1y * s + e2y * slope * c;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) { dx = 1; dy = 0; len = 1; }
            dirX = dx / len;
            dirY = dy / len;
        }

        /// <summary>Arrowhead tip and unit pointing direction of an X orbit direction arrow
        /// relative to the pivot. sign +1 = TiltUp (OnRotateX(+1), +Y -> -Z),
        /// sign -1 = TiltDown (OnRotateX(-1)); both arrows sit on the near/front half.
        /// The orbit parameter runs the other way when the camera is on the -X side
        /// (yaw in (0, pi)), so the displayed tangent accounts for that side.</summary>
        internal static void GetTiltArrow(double yaw, double pitch, int sign,
            out double tipX, out double tipY, out double dirX, out double dirY)
        {
            double theta = Math.PI * 0.5 - sign * TiltArrowAngle;
            GetTiltShape(yaw, pitch, out double e1x, out double e1y, out double e2x, out double e2y,
                out double slope);
            double c = Math.Cos(theta), s = Math.Sin(theta);
            tipX = TiltOrbitRadius * (e1x * c + e2x * slope * s);
            tipY = TiltOrbitRadius * (e1y * c + e2y * slope * s);
            GetTiltOrbitDerivative(e1x, e1y, e2x, e2y, slope, theta, out double tx, out double ty);
            double hand = TiltHand(yaw);
            dirX = sign * hand * tx;
            dirY = sign * hand * ty;
        }

        /// <summary>+1 when increasing the X orbit parameter is storage X-CW (tiltUp),
        /// -1 from the opposite camera side where the projected circle reverses.</summary>
        internal static double TiltHand(double yaw)
        {
            return Math.Sin(yaw) > 0 ? -1.0 : 1.0;
        }

        /// <summary>Ellipse parameter of a pointer position (local logical coordinates) relative
        /// to the X orbit, used for held-cursor drag accumulation and hit side selection.</summary>
        internal static double GetTiltOrbitAngle(double lx, double ly, double yaw, double pitch)
        {
            GetTiltShape(yaw, pitch, out double e1x, out double e1y, out double e2x, out double e2y,
                out double slope);
            double dx = lx - CenterX, dy = ly - CenterY;
            double u = (dx * e1x + dy * e1y) / TiltOrbitRadius;
            double v = (dx * e2x + dy * e2y) / (TiltOrbitRadius * slope);
            return Math.Atan2(v, u);
        }

        // --- Hit testing ---

        private PlacementHit CaptureHit => pressedHit != PlacementHit.None ? pressedHit : dragHit;

        internal static bool IsArrowHandle(PlacementHit hit)
        {
            switch (hit)
            {
                case PlacementHit.MoveXPos:
                case PlacementHit.MoveYPos:
                case PlacementHit.MoveZPos:
                case PlacementHit.RotateRight:
                case PlacementHit.RotateLeft:
                case PlacementHit.TiltUp:
                case PlacementHit.TiltDown:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>While a handle is captured, the pointer may only hit that same handle;
        /// all other visible or hidden handles are filtered out.</summary>
        internal static PlacementHit FilterHitForCapture(PlacementHit hit, PlacementHit capture)
        {
            if (capture == PlacementHit.None) return hit;
            return hit == capture ? capture : PlacementHit.None;
        }

        internal PlacementHit HitTestAt(double lx, double ly)
        {
            PlacementHit hit = HitTestDisplayedRaw(lx, ly);
            return FilterHitForCapture(hit, CaptureHit);
        }

        private PlacementHit HitTestDisplayedRaw(double lx, double ly)
        {
            EnsureAxisDisplayReady();
            return HitTestViewCore(lx, ly, viewYaw, viewPitch,
                axisDisplayUx, axisDisplayUy, axisDisplayDepth, axisDisplayTip);
        }

        internal static PlacementHit HitTestView(double lx, double ly, double yaw, double pitch)
        {
            double[] ux = new double[3], uy = new double[3], depth = new double[3];
            GetAxisDirections(yaw, pitch, ux, uy, depth);
            double[] tips = { AxisLength, AxisLength, AxisLength };
            return HitTestViewCore(lx, ly, yaw, pitch, ux, uy, depth, tips);
        }

        private static PlacementHit HitTestViewCore(double lx, double ly, double yaw, double pitch,
            double[] ux, double[] uy, double[] depth, double[] tipLengths)
        {
            double dx = lx - CenterX, dy = ly - CenterY;
            if (dx * dx + dy * dy <= CenterDotRadius * CenterDotRadius) return PlacementHit.None;

            PlacementHit axisHit = PlacementHit.None;
            double axisScore = double.MaxValue, axisDepth = double.MaxValue;
            double axisTipDelta = double.MaxValue;
            for (int a = 0; a < 3; a++)
            {
                double tip = tipLengths[a];
                double along = dx * ux[a] + dy * uy[a];
                if (along < AxisHitStart || along > tip + (AxisHitEnd - AxisLength)) continue;
                double perp = Math.Abs(dx * uy[a] - dy * ux[a]);
                if (perp > AxisHitHalf) continue;
                double tipDelta = Math.Abs(along - tip);
                bool better = axisHit == PlacementHit.None || perp < axisScore - 0.5;
                if (!better && perp <= axisScore + 0.5)
                {
                    if (tipDelta < axisTipDelta - 1e-6) better = true;
                    else if (Math.Abs(tipDelta - axisTipDelta) <= 1e-6 && depth[a] < axisDepth)
                        better = true;
                }
                if (better)
                {
                    axisHit = MoveHitForAxis(a);
                    axisScore = perp;
                    axisDepth = depth[a];
                    axisTipDelta = tipDelta;
                }
            }

            GetHoopShape(yaw, pitch, out double rx, out double ry);
            PlacementHit hoopHit = PlacementHit.None;
            double hoopScore = double.MaxValue;
            bool hoopArrow = false;
            double phiP = Math.Atan2(dy / ry, dx / rx);

            for (int sign = -1; sign <= 1; sign += 2)
            {
                GetHoopArrow(yaw, pitch, sign, out double tipX, out double tipY, out double dirX, out double dirY);
                double hx = tipX - dirX * HoopArrowLength * (2.0 / 3.0);
                double hy = tipY - dirY * HoopArrowLength * (2.0 / 3.0);
                double d = Math.Sqrt((dx - hx) * (dx - hx) + (dy - hy) * (dy - hy));
                if (d <= HoopArrowHit && d < hoopScore)
                {
                    hoopScore = d;
                    hoopHit = sign > 0 ? PlacementHit.RotateRight : PlacementHit.RotateLeft;
                    hoopArrow = true;
                }
            }

            // Camera-near half of the ring: phi in (-pi, 0). The screen-right side is
            // increasing phi = RotateLeft (storage Y-CW); the left side is RotateRight.
            const int Segments = 48;
            double prevX = rx * Math.Cos(-Math.PI), prevY = ry * Math.Sin(-Math.PI);
            double sideValue = Math.Sin(phiP + Math.PI / 2);
            PlacementHit sideHit = sideValue >= 0 ? PlacementHit.RotateLeft : PlacementHit.RotateRight;
            for (int i = 1; i <= Segments; i++)
            {
                double phi = -Math.PI + Math.PI * i / Segments;
                double x = rx * Math.Cos(phi), y = ry * Math.Sin(phi);
                double d = PointSegmentDistance(dx, dy, prevX, prevY, x, y);
                if (d <= HoopHitBand && d < hoopScore)
                {
                    hoopScore = d;
                    hoopHit = sideHit;
                    hoopArrow = false;
                }
                prevX = x;
                prevY = y;
            }

            PlacementHit tiltHit = PlacementHit.None;
            double tiltScore = double.MaxValue;
            bool tiltArrow = false;
            const int TiltSegments = 16;
            for (int sign = -1; sign <= 1; sign += 2)
            {
                // Near/front half only; first half belongs to TiltUp, second to TiltDown.
                double theta0 = sign > 0 ? 0 : Math.PI * 0.5;
                double theta1 = sign > 0 ? Math.PI * 0.5 : Math.PI;
                GetTiltOrbitPoint(yaw, pitch, theta0, out double ax, out double ay, out _);
                for (int i = 1; i <= TiltSegments; i++)
                {
                    double theta = theta0 + (theta1 - theta0) * i / TiltSegments;
                    GetTiltOrbitPoint(yaw, pitch, theta, out double bx, out double by, out _);
                    double d = PointSegmentDistance(dx, dy, ax, ay, bx, by);
                    if (d <= TiltHitBand && d < tiltScore)
                    {
                        tiltScore = d;
                        tiltHit = sign > 0 ? PlacementHit.TiltUp : PlacementHit.TiltDown;
                        tiltArrow = false;
                    }
                    ax = bx;
                    ay = by;
                }
                GetTiltArrow(yaw, pitch, sign, out double tipX, out double tipY, out double dirX, out double dirY);
                double hx = tipX - dirX * TiltArrowLength * (2.0 / 3.0);
                double hy = tipY - dirY * TiltArrowLength * (2.0 / 3.0);
                double dh = Math.Sqrt((dx - hx) * (dx - hx) + (dy - hy) * (dy - hy));
                if (dh <= TiltArrowHit && dh < tiltScore)
                {
                    tiltScore = dh;
                    tiltHit = sign > 0 ? PlacementHit.TiltUp : PlacementHit.TiltDown;
                    tiltArrow = true;
                }
            }

            // Nearest handle wins; a small bonus lets an arrowhead sitting on the other
            // orbit still be picked instead of the arc behind it.
            const double ArrowHitBonus = 3;
            PlacementHit best = axisHit;
            bool axisArrow = axisHit != PlacementHit.None && axisTipDelta <= HeadLength;
            double bestRank = axisHit != PlacementHit.None
                ? axisScore - (axisArrow ? ArrowHitBonus : 0)
                : double.MaxValue;
            if (hoopHit != PlacementHit.None)
            {
                double rank = hoopScore - (hoopArrow ? ArrowHitBonus : 0);
                if (rank < bestRank) { best = hoopHit; bestRank = rank; }
            }
            if (tiltHit != PlacementHit.None)
            {
                double rank = tiltScore - (tiltArrow ? ArrowHitBonus : 0);
                if (rank < bestRank) { best = tiltHit; bestRank = rank; }
            }
            return best;
        }

        private static PlacementHit MoveHitForAxis(int axis)
        {
            switch (axis)
            {
                case 0: return PlacementHit.MoveXPos;
                case 1: return PlacementHit.MoveYPos;
                default: return PlacementHit.MoveZPos;
            }
        }

        private static int AxisForMove(PlacementHit hit)
        {
            switch (hit)
            {
                case PlacementHit.MoveXPos: return 0;
                case PlacementHit.MoveYPos: return 1;
                case PlacementHit.MoveZPos: return 2;
                default: return -1;
            }
        }

        private static double PointSegmentDistance(double px, double py,
            double ax, double ay, double bx, double by)
        {
            double vx = bx - ax, vy = by - ay;
            double len2 = vx * vx + vy * vy;
            double t = len2 <= 1e-9 ? 0 : Math.Clamp(((px - ax) * vx + (py - ay) * vy) / len2, 0, 1);
            double qx = ax + vx * t, qy = ay + vy * t;
            return Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));
        }

        // --- Input ---

        private bool CanInteract()
        {
            return visible && capi != null && capi.Input != null && !capi.Input.MouseGrabbed;
        }

        private void ToLocal(double sx, double sy, out double lx, out double ly)
        {
            double w = panelBounds.OuterWidth;
            double s = w > 1 ? w / PanelW : 1;
            lx = (sx - panelBounds.absX) / s;
            ly = (sy - panelBounds.absY) / s;
        }

        private bool TryLocal(double sx, double sy, out double lx, out double ly)
        {
            lx = ly = 0;
            if (panelBounds == null) return false;
            double w = panelBounds.OuterWidth, h = panelBounds.OuterHeight;
            if (w <= 1 || h <= 1) return false;
            double x = panelBounds.absX, y = panelBounds.absY;
            if (sx < x || sx >= x + w || sy < y || sy >= y + h) return false;
            double s = w / PanelW;
            lx = (sx - x) / s;
            ly = (sy - y) / s;
            return true;
        }

        private bool IsPointerInGizmo()
        {
            if (capi?.Input == null) return false;
            return TryLocal(capi.Input.MouseX, capi.Input.MouseY, out _, out _);
        }

        // Keep the gizmo orientation fixed while the pointer is anywhere over the gizmo area
        // (including approaching a handle) and throughout a press/drag; resume tracking once the
        // pointer is clear and no handle is captured.
        private void UpdateViewIfFree()
        {
            if (pressedHit != PlacementHit.None || dragHit != PlacementHit.None) return;
            if (IsPointerInGizmo()) return;
            UpdateView();
        }

        /// <summary>True only over an actual handle, so empty space around the floating gizmo
        /// never swallows world clicks.</summary>
        public bool ContainsScreenPoint(double sx, double sy)
        {
            if (!visible) return false;
            if (!TryLocal(sx, sy, out double lx, out double ly)) return false;
            UpdateViewIfFree();
            return HitTestAt(lx, ly) != PlacementHit.None;
        }

        public override bool ShouldReceiveMouseEvents() => CanInteract();

        public override void OnMouseDown(MouseEvent args)
        {
            if (!CanInteract()) return;
            if (panelBounds == null) return;
            if (!TryLocal(args.X, args.Y, out double lx, out double ly)) return;
            if (pressedHit != PlacementHit.None || dragHit != PlacementHit.None)
            {
                args.Handled = true;
                return;
            }
            PlacementHit hit = HitTestAt(lx, ly);
            if (hit == PlacementHit.None) return;
            args.Handled = true;
            if (args.Button != EnumMouseButton.Left) return;
            pressedHit = hit;
            hover = hit;
            dragHit = hit;
            dragAxis = AxisForMove(hit);
            dragStartX = lx;
            dragStartY = ly;
            dragMoved = false;
            dragLeft = 0;
            dragLastAlong = 0;
            dragOrbitAccum = 0;
            dragOrbitPrev = 0;
            if (dragAxis >= 0)
            {
                double[] ux = new double[3], uy = new double[3], depth = new double[3], tips = new double[3];
                GetDisplayedAxes(ux, uy, depth, tips);
                dragUx = ux[dragAxis];
                dragUy = uy[dragAxis];
            }
            else if (IsOrbitHit(hit))
            {
                dragOrbitPrev = OrbitParameterAt(hit, lx, ly);
            }
            else
            {
                Activate(hit);
            }
        }

        public override void OnMouseMove(MouseEvent args)
        {
            if (!CanInteract())
            {
                hover = PlacementHit.None;
                CancelDrag();
                return;
            }
            if (panelBounds == null) return;
            if (dragHit != PlacementHit.None)
            {
                ToLocal(args.X, args.Y, out double dlx, out double dly);
                args.Handled = true;
                hover = dragHit;
                if (dragAxis >= 0)
                {
                    double along = (dlx - dragStartX) * dragUx + (dly - dragStartY) * dragUy;
                    dragLeft += along - dragLastAlong;
                    dragLastAlong = along;
                    int steps = 0;
                    while (dragLeft >= DragStepPx)
                    {
                        dragLeft -= DragStepPx;
                        steps++;
                    }
                    while (dragLeft <= -DragStepPx)
                    {
                        dragLeft += DragStepPx;
                        steps--;
                    }
                    if (steps != 0)
                    {
                        // Batch the whole event's translation into one callback.
                        MoveAxis(dragAxis, steps * MoveStepVoxels);
                        dragMoved = true;
                    }
                }
                else if (IsOrbitHit(dragHit))
                {
                    double param = OrbitParameterAt(dragHit, dlx, dly);
                    double delta = AngleDelta(param, dragOrbitPrev);
                    dragOrbitPrev = param;
                    dragOrbitAccum += delta;
                    double mx = dlx - dragStartX, my = dly - dragStartY;
                    if (mx * mx + my * my > DragClickSlop * DragClickSlop) dragMoved = true;
                    int steps = 0;
                    while (dragOrbitAccum >= OrbitStepAngle)
                    {
                        dragOrbitAccum -= OrbitStepAngle;
                        steps++;
                    }
                    while (dragOrbitAccum <= -OrbitStepAngle)
                    {
                        dragOrbitAccum += OrbitStepAngle;
                        steps--;
                    }
                    if (steps != 0)
                    {
                        dragMoved = true;
                        RotateOrbit(dragHit, steps);
                    }
                }
                return;
            }
            if (!TryLocal(args.X, args.Y, out double lx, out double ly))
            {
                hover = PlacementHit.None;
                UpdateView();
                return;
            }
            // Pointer is within the gizmo area: orientation stays frozen.
            PlacementHit h = HitTestAt(lx, ly);
            if (h != PlacementHit.None) args.Handled = true;
            hover = h;
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (!CanInteract())
            {
                hover = PlacementHit.None;
                CancelDrag();
                return;
            }
            bool inPanel = TryLocal(args.X, args.Y, out double lx, out double ly);
            PlacementHit rawHit = inPanel ? HitTestDisplayedRaw(lx, ly) : PlacementHit.None;
            PlacementHit hitHere = FilterHitForCapture(rawHit, CaptureHit);
            bool left = args.Button == EnumMouseButton.Left;
            bool hadDrag = dragHit != PlacementHit.None && left;
            bool hadPress = pressedHit != PlacementHit.None && left;
            if (hitHere != PlacementHit.None || hadDrag || hadPress) args.Handled = true;
            if (hadDrag)
            {
                PlacementHit hit = dragHit;
                bool moved = dragMoved;
                CancelDrag();
                // A plain click (no drag) on the captured handle moves one fixed step.
                if (!moved && hitHere == hit) Activate(hit);
            }
            else if (hadPress)
            {
                pressedHit = PlacementHit.None;
            }
            // After capture ends, hover reflects whatever handle is now under the pointer.
            hover = rawHit;
        }

        public override void OnMouseWheel(MouseWheelEventArgs args)
        {
            if (!CanInteract() || args == null || args.IsHandled) return;
            if (pressedHit != PlacementHit.None || dragHit != PlacementHit.None)
            {
                if (IsPointerInGizmo()) args.SetHandled(true);
                return;
            }
            if (!TryLocal(capi.Input.MouseX, capi.Input.MouseY, out double lx, out double ly)) return;
            PlacementHit hit = HitTestAt(lx, ly);
            if (hit == PlacementHit.None) return;
            args.SetHandled(true);
            int axis = AxisForMove(hit);
            if (axis < 0 || args.delta == 0) return;
            MoveAxis(axis, args.delta > 0 ? MoveStepVoxels : -MoveStepVoxels);
        }

        private void CancelDrag()
        {
            dragHit = PlacementHit.None;
            pressedHit = PlacementHit.None;
            dragAxis = -1;
            dragMoved = false;
            dragLeft = 0;
            dragLastAlong = 0;
            dragOrbitAccum = 0;
            dragOrbitPrev = 0;
        }

        private static bool IsOrbitHit(PlacementHit hit)
        {
            return hit == PlacementHit.RotateRight || hit == PlacementHit.RotateLeft ||
                hit == PlacementHit.TiltUp || hit == PlacementHit.TiltDown;
        }

        private double OrbitParameterAt(PlacementHit hit, double lx, double ly)
        {
            if (hit == PlacementHit.TiltUp || hit == PlacementHit.TiltDown)
                return GetTiltOrbitAngle(lx, ly, viewYaw, viewPitch);
            GetHoopShape(viewYaw, viewPitch, out double rx, out double ry);
            return Math.Atan2((ly - CenterY) / ry, (lx - CenterX) / rx);
        }

        private void RotateOrbit(PlacementHit hit, int steps)
        {
            int dir = steps > 0 ? 1 : -1;
            bool yOrbit = hit == PlacementHit.RotateRight || hit == PlacementHit.RotateLeft;
            if (!yOrbit) dir = (int)(dir * TiltHand(viewYaw));
            for (int i = 0; i < Math.Abs(steps); i++)
            {
                if (yOrbit) OnRotateY?.Invoke(dir);
                else OnRotateX?.Invoke(dir);
            }
        }

        private void Activate(PlacementHit hit)
        {
            switch (hit)
            {
                case PlacementHit.MoveXPos: OnMove?.Invoke(MoveStepVoxels, 0, 0); break;
                case PlacementHit.MoveYPos: OnMove?.Invoke(0, MoveStepVoxels, 0); break;
                case PlacementHit.MoveZPos: OnMove?.Invoke(0, 0, MoveStepVoxels); break;
                // Mirrored screen right (increasing phi) is storage Y-CW; left is Y-CCW.
                case PlacementHit.RotateRight: OnRotateY?.Invoke(-1); break;
                case PlacementHit.RotateLeft: OnRotateY?.Invoke(+1); break;
                case PlacementHit.TiltUp: OnRotateX?.Invoke(+1); break;
                case PlacementHit.TiltDown: OnRotateX?.Invoke(-1); break;
            }
        }

        private void MoveAxis(int axis, int amount)
        {
            if (amount == 0) return;
            switch (axis)
            {
                case 0: OnMove?.Invoke(amount, 0, 0); break;
                case 1: OnMove?.Invoke(0, amount, 0); break;
                case 2: OnMove?.Invoke(0, 0, amount); break;
            }
        }

        // --- Rendering ---

        private void EnsurePreview()
        {
            if (storage == null)
            {
                DisposePreview();
                return;
            }
            bool stale = !ReferenceEquals(previewStorage, storage)
                || previewVersion != storage.ModelVersion
                || (previewTexture != null && GpuModelPreview.NeedsCpuFallback(previewTexture));
            if (stale)
            {
                // If a translation callback still bumps the model version mid-drag, keep the
                // current miniature alive until release instead of flashing a blank texture.
                if (previewVersion != storage.ModelVersion && previewTexture != null &&
                    dragAxis >= 0 && ReferenceEquals(previewStorage, storage) &&
                    !GpuModelPreview.NeedsCpuFallback(previewTexture))
                    return;
                DisposePreview();
                previewStorage = storage;
                previewVersion = storage.ModelVersion;
                previewYaw = viewYaw;
                previewPitch = viewPitch;
                previewMs = capi?.ElapsedMilliseconds ?? 0;
                if (storage.GetBlockCount() == 0) return;
                previewTexture = ModelPreview.CreatePreviewTexture3D(capi, storage, PreviewTexSize, previewYaw, previewPitch);
                return;
            }
            if (previewTexture == null) return;
            if (previewTexture is GpuPreviewTexture gpu)
            {
                // Re-render the existing mesh from the new view; no CPU rebuild.
                if (!gpu.Disposed && !gpu.RenderFailed) gpu.SetView(viewYaw, viewPitch);
                previewYaw = viewYaw;
                previewPitch = viewPitch;
                return;
            }
            if (Math.Abs(AngleDelta(viewYaw, previewYaw)) < PreviewRegenYaw &&
                Math.Abs(viewPitch - previewPitch) < PreviewRegenPitch) return;
            long now = capi?.ElapsedMilliseconds ?? 0;
            if (now - previewMs < PreviewRegenIntervalMs) return;
            // CPU fallback: full rasterisation is throttled to meaningful view changes.
            var old = previewTexture;
            previewTexture = ModelPreview.CreatePreviewTexture3D(capi, storage, PreviewTexSize, viewYaw, viewPitch);
            previewYaw = viewYaw;
            previewPitch = viewPitch;
            previewMs = now;
            try { old?.Dispose(); } catch { }
        }

        private static double AngleDelta(double a, double b)
        {
            double d = a - b;
            double twoPi = 2 * Math.PI;
            while (d > Math.PI) d -= twoPi;
            while (d < -Math.PI) d += twoPi;
            return d;
        }

        private void DisposePreview()
        {
            try { previewTexture?.Dispose(); } catch { }
            previewTexture = null;
            previewStorage = null;
            previewVersion = -1;
            previewYaw = 999;
            previewPitch = 999;
        }

        private void EnsureOverlay()
        {
            if (panelBounds == null) return;
            double s = panelBounds.OuterWidth / PanelW;
            if (s <= 0) return;
            int iw = Math.Max(1, (int)Math.Round(panelBounds.OuterWidth));
            int ih = Math.Max(1, (int)Math.Round(panelBounds.OuterHeight));

            PlacementHit capture = CaptureHit;
            EnsureAxisDisplayReady();

            if (backTexture == null || backW != iw || backH != ih || Math.Abs(backScale - s) > 0.0001 ||
                Math.Abs(backYaw - viewYaw) > 1e-6 || Math.Abs(backPitch - viewPitch) > 1e-6 ||
                backCapture != capture)
            {
                backW = iw;
                backH = ih;
                backScale = s;
                backYaw = viewYaw;
                backPitch = viewPitch;
                backCapture = capture;
                using (var surface = new ImageSurface(Format.ARGB32, iw, ih))
                {
                    using (var ctx = new Context(surface))
                    {
                        ctx.Antialias = Antialias.Best;
                        DrawBackOverlay(ctx, s, capture);
                    }
                    surface.Flush();
                    if (backTexture == null) backTexture = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref backTexture);
                }
            }

            if (overlayTexture == null || overlayW != iw || overlayH != ih ||
                overlayHover != hover || overlayCapture != capture ||
                overlayAxisRevision != axisDisplayRevision ||
                Math.Abs(overlayScale - s) > 0.0001 ||
                Math.Abs(overlayYaw - viewYaw) > 1e-6 || Math.Abs(overlayPitch - viewPitch) > 1e-6)
            {
                overlayW = iw;
                overlayH = ih;
                overlayHover = hover;
                overlayScale = s;
                overlayYaw = viewYaw;
                overlayPitch = viewPitch;
                overlayCapture = capture;
                overlayAxisRevision = axisDisplayRevision;
                using (var surface = new ImageSurface(Format.ARGB32, iw, ih))
                {
                    using (var ctx = new Context(surface))
                    {
                        ctx.Antialias = Antialias.Best;
                        DrawOverlay(ctx, s, hover, capture);
                    }
                    surface.Flush();
                    if (overlayTexture == null) overlayTexture = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref overlayTexture);
                }
            }
        }

        internal void DrawBackOverlay(Context ctx, double s, PlacementHit capture = PlacementHit.None)
        {
            // Any captured arrow hides the rest of the gizmo, including the far halves of both orbits.
            if (IsArrowHandle(capture)) return;
            double cx = CenterX * s, cy = CenterY * s;
            GetHoopShape(viewYaw, viewPitch, out double rx, out double ry);
            // Far half of the horizontal ring, behind the miniature.
            StrokeHoopArc(ctx, cx, cy, rx, ry, s, 0, Math.PI, 134, 202, 255, 0.42, 2.6);
            GetTiltShape(viewYaw, viewPitch, out double e1x, out double e1y, out double e2x,
                out double e2y, out double slope);
            StrokeTiltArc(ctx, cx, cy, s, e1x, e1y, e2x, e2y, slope, Math.PI, 2 * Math.PI,
                255, 208, 96, 0.38, 2.6);
        }

        internal void DrawOverlay(Context ctx, double s, PlacementHit hover,
            PlacementHit capture = PlacementHit.None)
        {
            double cx = CenterX * s, cy = CenterY * s;
            bool arrowCapture = IsArrowHandle(capture);

            if (!arrowCapture || capture == PlacementHit.RotateRight || capture == PlacementHit.RotateLeft)
                DrawHoopFront(ctx, cx, cy, s, hover, capture);
            if (!arrowCapture || capture == PlacementHit.TiltUp)
                DrawTiltSide(ctx, cx, cy, s, +1, hover == PlacementHit.TiltUp);
            if (!arrowCapture || capture == PlacementHit.TiltDown)
                DrawTiltSide(ctx, cx, cy, s, -1, hover == PlacementHit.TiltDown);

            double[] ux = new double[3], uy = new double[3], depth = new double[3], tips = new double[3];
            GetDisplayedAxes(ux, uy, depth, tips);
            int[] order = { 0, 1, 2 };
            for (int i = 0; i < 3; i++)
                for (int j = i + 1; j < 3; j++)
                    if (depth[order[j]] > depth[order[i]])
                    {
                        int t = order[i];
                        order[i] = order[j];
                        order[j] = t;
                    }
            for (int i = 0; i < 3; i++)
            {
                int a = order[i];
                PlacementHit axisHit = MoveHitForAxis(a);
                if (arrowCapture && capture != axisHit) continue;
                DrawAxisArrow(ctx, cx, cy, s, ux[a], uy[a], tips[a],
                    AxisColors[a][0], AxisColors[a][1], AxisColors[a][2],
                    hover == axisHit);
            }

            // White center dot covers the three axis joins.
            ctx.Save();
            VoxelTheme.SetColor(ctx, 236, 255, 255, 1);
            ctx.Arc(cx, cy, CenterDotRadius * s, 0, 2 * Math.PI);
            ctx.FillPreserve();
            VoxelTheme.SetColor(ctx, 20, 35, 51, 1);
            ctx.LineWidth = Math.Max(1, 2 * s);
            ctx.Stroke();
            ctx.Restore();
        }

        private void DrawHoopFront(Context ctx, double cx, double cy, double s, PlacementHit hover,
            PlacementHit capture)
        {
            GetHoopShape(viewYaw, viewPitch, out double rx, out double ry);
            bool leftOnly = capture == PlacementHit.RotateRight;
            bool rightOnly = capture == PlacementHit.RotateLeft;
            if (!rightOnly)
            {
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI, -Math.PI * 0.5, 16, 27, 33, 1, 5.6);
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI, -Math.PI * 0.5, 134, 202, 255, 1, 3.4);
            }
            if (!leftOnly)
            {
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI * 0.5, 0, 16, 27, 33, 1, 5.6);
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI * 0.5, 0, 134, 202, 255, 1, 3.4);
            }
            if (hover == PlacementHit.RotateRight && !rightOnly)
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI, -Math.PI * 0.5, 176, 226, 255, 1, 4.2);
            else if (hover == PlacementHit.RotateLeft && !leftOnly)
                StrokeHoopArc(ctx, cx, cy, rx, ry, s, -Math.PI * 0.5, 0, 176, 226, 255, 1, 4.2);
            if (!rightOnly) DrawHoopArrow(ctx, cx, cy, s, +1, hover == PlacementHit.RotateRight);
            if (!leftOnly) DrawHoopArrow(ctx, cx, cy, s, -1, hover == PlacementHit.RotateLeft);
        }

        private static void StrokeTiltArc(Context ctx, double cx, double cy, double s,
            double e1x, double e1y, double e2x, double e2y, double slope,
            double theta0, double theta1, int r, int g, int b, double alpha, double width)
        {
            if (theta1 <= theta0) return;
            int n = Math.Max(2, (int)Math.Ceiling(24 * (theta1 - theta0) / Math.PI));
            ctx.Save();
            VoxelTheme.SetColor(ctx, r, g, b, alpha);
            ctx.LineWidth = width * s;
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            for (int i = 0; i <= n; i++)
            {
                double theta = theta0 + (theta1 - theta0) * i / n;
                double c = Math.Cos(theta), sn = Math.Sin(theta);
                double x = cx + TiltOrbitRadius * (e1x * c + e2x * slope * sn) * s;
                double y = cy + TiltOrbitRadius * (e1y * c + e2y * slope * sn) * s;
                if (i == 0) ctx.MoveTo(x, y); else ctx.LineTo(x, y);
            }
            ctx.Stroke();
            ctx.Restore();
        }

        private void DrawTiltSide(Context ctx, double cx, double cy, double s, int sign, bool hot)
        {
            GetTiltShape(viewYaw, viewPitch, out double e1x, out double e1y, out double e2x,
                out double e2y, out double slope);
            double theta0 = sign > 0 ? 0 : Math.PI * 0.5;
            double theta1 = sign > 0 ? Math.PI * 0.5 : Math.PI;

            StrokeTiltArc(ctx, cx, cy, s, e1x, e1y, e2x, e2y, slope, theta0, theta1,
                16, 27, 33, 1, 5.2);
            StrokeTiltArc(ctx, cx, cy, s, e1x, e1y, e2x, e2y, slope, theta0, theta1,
                255, hot ? 243 : 208, hot ? 200 : 96, 1, hot ? 4.0 : 3.0);

            GetTiltArrow(viewYaw, viewPitch, sign, out double tipX, out double tipY,
                out double dirX, out double dirY);
            double px = cx + tipX * s, py = cy + tipY * s;
            double bx = px - dirX * TiltArrowLength * s;
            double by = py - dirY * TiltArrowLength * s;
            double nx = -dirY, ny = dirX;

            ctx.Save();
            VoxelTheme.SetColor(ctx, 255, hot ? 243 : 208, hot ? 200 : 96, 1);
            ctx.MoveTo(px, py);
            ctx.LineTo(bx + nx * TiltArrowHalf * s, by + ny * TiltArrowHalf * s);
            ctx.LineTo(bx - nx * TiltArrowHalf * s, by - ny * TiltArrowHalf * s);
            ctx.ClosePath();
            ctx.FillPreserve();
            VoxelTheme.SetColor(ctx, 16, 27, 33, 1);
            ctx.LineWidth = Math.Max(1, 1.5 * s);
            ctx.LineJoin = LineJoin.Round;
            ctx.Stroke();
            ctx.Restore();
        }

        private static void StrokeHoopArc(Context ctx, double cx, double cy, double rx, double ry, double s,
            double phi0, double phi1, int r, int g, int b, double alpha, double width)
        {
            if (phi1 <= phi0) return;
            int n = Math.Max(2, (int)Math.Ceiling(48 * (phi1 - phi0) / Math.PI));
            ctx.Save();
            VoxelTheme.SetColor(ctx, r, g, b, alpha);
            ctx.LineWidth = width * s;
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            for (int i = 0; i <= n; i++)
            {
                double phi = phi0 + (phi1 - phi0) * i / n;
                double x = cx + rx * Math.Cos(phi) * s;
                double y = cy + ry * Math.Sin(phi) * s;
                if (i == 0) ctx.MoveTo(x, y); else ctx.LineTo(x, y);
            }
            ctx.Stroke();
            ctx.Restore();
        }

        private void DrawHoopArrow(Context ctx, double cx, double cy, double s, int sign, bool hot)
        {
            GetHoopArrow(viewYaw, viewPitch, sign, out double tipX, out double tipY, out double dirX, out double dirY);
            double px = cx + tipX * s, py = cy + tipY * s;
            double bx = px - dirX * HoopArrowLength * s;
            double by = py - dirY * HoopArrowLength * s;
            double nx = -dirY, ny = dirX;
            double b1x = bx + nx * HoopArrowHalf * s, b1y = by + ny * HoopArrowHalf * s;
            double b2x = bx - nx * HoopArrowHalf * s, b2y = by - ny * HoopArrowHalf * s;

            ctx.Save();
            VoxelTheme.SetColor(ctx, hot ? 176 : 134, hot ? 226 : 202, 255, 1);
            ctx.MoveTo(px, py);
            ctx.LineTo(b1x, b1y);
            ctx.LineTo(b2x, b2y);
            ctx.ClosePath();
            ctx.FillPreserve();
            VoxelTheme.SetColor(ctx, 16, 27, 33, 1);
            ctx.LineWidth = Math.Max(1, 1.5 * s);
            ctx.LineJoin = LineJoin.Round;
            ctx.Stroke();
            ctx.Restore();
        }

        private static void DrawAxisArrow(Context ctx, double cx, double cy, double s,
            double ux, double uy, double length, int r, int g, int b, bool hot)
        {
            if (hot)
            {
                r += (255 - r) * 35 / 100;
                g += (255 - g) * 35 / 100;
                b += (255 - b) * 35 / 100;
            }
            double shaft = Math.Max(0, length - HeadLength);
            double[,] pts =
            {
                { 0, ShaftHalf }, { shaft, ShaftHalf }, { shaft, HeadHalf }, { length, 0 },
                { shaft, -HeadHalf }, { shaft, -ShaftHalf }, { 0, -ShaftHalf }
            };
            ctx.Save();
            VoxelTheme.SetColor(ctx, r, g, b, 1);
            for (int i = 0; i < pts.GetLength(0); i++)
            {
                double t = pts[i, 0], n = pts[i, 1];
                double px = cx + (ux * t - uy * n) * s;
                double py = cy + (uy * t + ux * n) * s;
                if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
            }
            ctx.ClosePath();
            ctx.FillPreserve();
            VoxelTheme.SetColor(ctx, 16, 27, 33, 1);
            ctx.LineWidth = Math.Max(1, 1.25 * s);
            ctx.LineJoin = LineJoin.Round;
            ctx.Stroke();
            ctx.Restore();
        }

        public override void OnRenderGUI(float deltaTime)
        {
            if (!visible) return;
            base.OnRenderGUI(deltaTime);
            if (storage == null || panelBounds == null) return;
            UpdateViewIfFree();
            TickAxisDisplay();
            EnsurePreview();
            EnsureOverlay();

            double s = panelBounds.OuterWidth / PanelW;
            if (s <= 0) return;
            double rx = panelBounds.renderX, ry = panelBounds.renderY;
            double previewPx = rx + (CenterX - PreviewSize * 0.5) * s;
            double previewPy = ry + (CenterY - PreviewSize * 0.5) * s;
            double previewPw = PreviewSize * s;

            capi.Render.GlPushMatrix();
            try
            {
                capi.Render.GlTranslate(0f, 0f, -150f);
                if (backTexture != null && backTexture.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(backTexture.TextureId,
                        (float)rx, (float)ry,
                        (float)panelBounds.OuterWidth, (float)panelBounds.OuterHeight, 51f);
                if (previewTexture != null && previewTexture.TextureId != 0)
                {
                    // SceneProjection keeps depth/up but mirrors left-right, so mirror the preview
                    // draw about its vertical centre (GUI pass has face culling disabled).
                    float midX = (float)(previewPx + previewPw * 0.5);
                    capi.Render.GlPushMatrix();
                    try
                    {
                        capi.Render.GlTranslate(midX, 0f, 0f);
                        capi.Render.GlScale(-1f, 1f, 1f);
                        capi.Render.GlTranslate(-midX, 0f, 0f);
                        capi.Render.Render2DTexturePremultipliedAlpha(previewTexture.TextureId,
                            (float)previewPx, (float)previewPy, (float)previewPw, (float)previewPw,
                            52f, new Vec4f(1f, 1f, 1f, 1f));
                    }
                    finally
                    {
                        capi.Render.GlPopMatrix();
                    }
                }
                if (overlayTexture != null && overlayTexture.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(overlayTexture.TextureId,
                        (float)rx, (float)ry,
                        (float)panelBounds.OuterWidth, (float)panelBounds.OuterHeight, 53f);
            }
            finally
            {
                capi.Render.GlPopMatrix();
            }
        }

        public override void Dispose()
        {
            visible = false;
            CancelDrag();
            DisposePreview();
            ResetAxisDisplay();
            try { overlayTexture?.Dispose(); } catch { }
            overlayTexture = null;
            try { backTexture?.Dispose(); } catch { }
            backTexture = null;
            base.Dispose();
        }
    }
}
