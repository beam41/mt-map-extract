using Newtonsoft.Json.Linq;

namespace MtExtract;

/// <summary>
/// The road network the in-game map draws on top of the world texture: every
/// <c>MotorTownRoad</c> actor in the persistent level, its <c>MotorTownRoadSplineComponent</c>
/// evaluated into a world-space polyline (UE centimetres, x/y/z), classified by
/// <c>RoadType</c>/<c>RoadFlags</c>, with its drawn width.
///
/// What the game itself does (from the actor's own fields):
/// - <c>MapDrawWidth == 0</c> hides a road from the map; a positive value is its drawn width.
/// - <c>MapDrawLateralOffset</c> shifts the drawn line sideways (along the spline's right vector).
/// - <c>MapDrawStartExtension</c>/<c>MapDrawEndExtension</c> (<c>EMTMapDrawEndExtension</c>:
///   Graph, Off, NearestRoad, GraphConnections) say whether an end is extended to the road it
///   connects to; everything but <c>Off</c> is approximated here as "snap to the nearest other road
///   within <see cref="SnapDistance"/>", which closes the gaps splines leave at junctions.
/// - Width otherwise comes from the lanes (<c>LaneWidth</c> x lane count) or, for
///   <c>bCopyFromLandscape</c> roads, from the landscape spline under the road
///   (2 x half-width x <c>CopyFromLandscapeWidthMultiplier</c>). Only the persistent level's
///   control points are read; roads over World Partition landscape splines (about two thirds)
///   fall back to <see cref="DefaultWidth"/>.
/// </summary>
public sealed class RoadExtractor(AssetSource assets)
{
    private const string WorldPath = "MotorTown/Content/Maps/Jeju/Jeju_World";

    /// <summary>Max chord deviation (cm) when flattening a spline segment into a polyline.</summary>
    private const double Tolerance = 25;
    /// <summary>Longest emitted polyline edge (cm), so the line still follows the ground in 3D.</summary>
    private const double MaxEdge = 5000;
    /// <summary>An end within this distance (cm) of another road is extended onto it.</summary>
    private const double SnapDistance = 2500;
    /// <summary>Landscape spline control points further than this (cm) from a road never lend it their width.</summary>
    private const double LandscapeMatchDistance = 1500;
    /// <summary><c>ULandscapeSplineControlPoint::Width</c>'s default half-width (cm).</summary>
    private const double LandscapeDefaultHalfWidth = 1000;
    /// <summary>Default lane width (cm) when a lane-defined road carries no LaneWidth.</summary>
    private const double DefaultLaneWidth = 350;
    /// <summary>Fallback drawn width (cm) for roads that define none.</summary>
    private const double DefaultWidth = 700;

    // EMTRoadFlags
    private const int FlagOffroad = 1, FlagDirt = 2, FlagGravel = 4, FlagMud = 256;

    private PackageJson World => assets.RequirePackage(WorldPath);

    private sealed record Road(string Name, string Kind, int Flags, double Width, bool Closed,
        List<Vec3> Points, bool ExtendStart, bool ExtendEnd, double? SpeedLimit, string? Course);

    /// <summary>Emitted as out_road.json.</summary>
    public JArray Roads()
    {
        var landscape = LandscapeWidths();
        var roads = new List<Road>();

        for (var index = 0; index < World.Exports.Count; index++)
        {
            if (World.Exports[index].ExportType != "MotorTownRoad") continue;
            var road = ReadRoad(World.Json(index), landscape);
            if (road is not null) roads.Add(road);
        }

        ExtendEnds(roads);

        var output = new JArray();
        foreach (var road in roads)
        {
            var points = new JArray();
            foreach (var p in road.Points)
            {
                points.Add(Math.Round(p.X));
                points.Add(Math.Round(p.Y));
                points.Add(Math.Round(p.Z));
            }
            var entry = new JObject
            {
                ["name"] = road.Name,
                ["kind"] = road.Kind,
                ["flags"] = road.Flags,
                ["width"] = Math.Round(road.Width),
            };
            if (road.SpeedLimit is { } speed) entry["speedLimit"] = speed;
            if (road.Course is not null) entry["course"] = road.Course;
            if (road.Closed) entry["closed"] = true;
            entry["points"] = points;
            output.Add(entry);
        }
        return (JArray)Output.JsNumbers(output);
    }

    private Road? ReadRoad(JObject actor, LandscapeIndex landscape)
    {
        var props = Props(actor);
        if (props is null) return null;

        var mapDrawWidth = (double?)props["MapDrawWidth"];
        if (mapDrawWidth is 0) return null; // the game's own "don't draw on the map"

        var splineIndex = ObjectIndex(props["Spline"]);
        if (splineIndex is null) return null;
        var spline = World.Json(splineIndex.Value);
        var splineProps = Props(spline);
        if (splineProps?["SplineCurves"]?["Position"]?["Points"] is not JArray keys || keys.Count < 2) return null;

        var closed = (bool?)splineProps["bClosedLoop"] ?? false;
        var transform = WorldTransform(splineIndex.Value);
        var local = Flatten(keys, closed);
        var lateral = (double?)props["MapDrawLateralOffset"] ?? 0;
        var points = new List<Vec3>(local.Count);
        for (var i = 0; i < local.Count; i++)
        {
            var p = local[i];
            if (lateral != 0)
            {
                var prev = local[Math.Max(i - 1, 0)];
                var next = local[Math.Min(i + 1, local.Count - 1)];
                var dx = next.X - prev.X;
                var dy = next.Y - prev.Y;
                var len = Math.Sqrt(dx * dx + dy * dy);
                // UE is left-handed (x forward, y right): the right vector of (dx, dy) is (-dy, dx).
                if (len > 0) p = p with { X = p.X - dy / len * lateral, Y = p.Y + dx / len * lateral };
            }
            points.Add(transform.Apply(p));
        }

        var roadType = (string?)props["RoadType"] ?? "EMTRoadType::Road";
        var flags = (int?)props["RoadFlags"] ?? 0;
        var kind = roadType switch
        {
            "EMTRoadType::Track_Course" => "track",
            "EMTRoadType::Track_RaceLine" => "raceline",
            _ when (flags & FlagMud) != 0 => "mud",
            _ when (flags & FlagOffroad) != 0 => "offroad",
            _ when (flags & FlagDirt) != 0 => "dirt",
            _ when (flags & FlagGravel) != 0 => "gravel",
            _ => "paved",
        };

        double width;
        if (mapDrawWidth is > 0) width = mapDrawWidth.Value;
        else if ((bool?)props["bCopyFromLandscape"] == true && landscape.HalfWidthNear(points) is { } halfWidth)
            width = 2 * halfWidth * ((double?)props["CopyFromLandscapeWidthMultiplier"] ?? 1);
        else
        {
            var lanes = ((int?)props["NumForwardLanes"] ?? 1) + ((int?)props["NumBackwardLanes"] ?? 1);
            width = props["LaneWidth"] is null && props["NumForwardLanes"] is null && props["NumBackwardLanes"] is null
                ? DefaultWidth
                : Math.Max(lanes, 1) * ((double?)props["LaneWidth"] ?? DefaultLaneWidth);
        }

        var speed = (double?)props["SpeedLimitKPH"];
        return new Road(
            (string?)actor["ActorLabel"] ?? (string?)actor["Name"] ?? "",
            kind, flags, width, closed, points,
            (string?)props["MapDrawStartExtension"] != "EMTMapDrawEndExtension::Off",
            (string?)props["MapDrawEndExtension"] != "EMTMapDrawEndExtension::Off",
            speed is > 0 and < 1000 ? speed : null,
            (string?)props["CourseKey"]);
    }

    // ------------------------------------------------------------------ spline evaluation

    /// <summary>
    /// Evaluates a UE <c>FInterpCurveVector</c> into a polyline: cubic Hermite per segment
    /// (<c>FMath::CubicInterp(P0, T0 * dt, P1, T1 * dt, a)</c>), linear and constant keys as UE does,
    /// subdivided until every chord is within <see cref="Tolerance"/>.
    /// </summary>
    private static List<Vec3> Flatten(JArray keys, bool closed)
    {
        var points = new List<Vec3> { Key(keys[0]).P };
        var count = closed ? keys.Count : keys.Count - 1;
        for (var i = 0; i < count; i++)
        {
            var a = Key(keys[i]);
            var b = Key(keys[(i + 1) % keys.Count]);
            var dt = i + 1 < keys.Count ? b.In - a.In : 1; // the loop key sits one unit on
            Func<double, Vec3> eval = a.Mode switch
            {
                "EInterpCurveMode::CIM_Linear" => t => Vec3.Lerp(a.P, b.P, t),
                "EInterpCurveMode::CIM_Constant" => t => t < 1 ? a.P : b.P,
                _ => t => Hermite(a.P, a.Leave * dt, b.P, b.Arrive * dt, t),
            };
            Subdivide(eval, 0, 1, a.P, b.P, points, 0);
        }
        return points;
    }

    private static void Subdivide(Func<double, Vec3> eval, double t0, double t1, Vec3 p0, Vec3 p1,
        List<Vec3> output, int depth)
    {
        var tm = (t0 + t1) / 2;
        var pm = eval(tm);
        // Check the curve at a quarter and three quarters too, so an S-bend through the chord's
        // midpoint is not mistaken for a straight line.
        var q1 = eval((t0 + tm) / 2);
        var q3 = eval((tm + t1) / 2);
        var error = Math.Max(DistanceToSegment(pm, p0, p1),
            Math.Max(DistanceToSegment(q1, p0, p1), DistanceToSegment(q3, p0, p1)));
        if (depth < 16 && (error > Tolerance || (p1 - p0).Length > MaxEdge))
        {
            Subdivide(eval, t0, tm, p0, pm, output, depth + 1);
            Subdivide(eval, tm, t1, pm, p1, output, depth + 1);
            return;
        }
        output.Add(p1);
    }

    private static Vec3 Hermite(Vec3 p0, Vec3 t0, Vec3 p1, Vec3 t1, double a)
    {
        var a2 = a * a;
        var a3 = a2 * a;
        return p0 * (2 * a3 - 3 * a2 + 1) + t0 * (a3 - 2 * a2 + a) + t1 * (a3 - a2) + p1 * (-2 * a3 + 3 * a2);
    }

    private sealed record CurveKey(double In, Vec3 P, Vec3 Arrive, Vec3 Leave, string Mode);

    private static CurveKey Key(JToken key) => new(
        (double?)key["InVal"] ?? 0,
        Vec3.Of(key["OutVal"]), Vec3.Of(key["ArriveTangent"]), Vec3.Of(key["LeaveTangent"]),
        (string?)key["InterpMode"] ?? "EInterpCurveMode::CIM_CurveAuto");

    // ------------------------------------------------------------------ junction extension

    /// <summary>
    /// Extends every road end that the game extends (anything but <c>Off</c>) to the nearest point
    /// of another road within <see cref="SnapDistance"/>, so junctions read as connected the way
    /// the in-game map draws them. Roads of different families (track vs. road) never snap together.
    /// </summary>
    private static void ExtendEnds(List<Road> roads)
    {
        var grid = new SegmentGrid(SnapDistance);
        for (var r = 0; r < roads.Count; r++)
        {
            var pts = roads[r].Points;
            for (var i = 0; i + 1 < pts.Count; i++) grid.Add(r, pts[i], pts[i + 1]);
        }

        var extensions = new List<(int Road, bool AtStart, Vec3 Target)>();
        for (var r = 0; r < roads.Count; r++)
        {
            var road = roads[r];
            if (road.Closed || road.Points.Count < 2) continue;
            var track = IsTrack(road.Kind);
            if (road.ExtendStart && Snap(road.Points[0]) is { } s) extensions.Add((r, true, s));
            if (road.ExtendEnd && Snap(road.Points[^1]) is { } e) extensions.Add((r, false, e));
            continue;

            Vec3? Snap(Vec3 end)
            {
                Vec3? best = null;
                var bestDistance = SnapDistance;
                foreach (var (other, a, b) in grid.Near(end))
                {
                    if (other == r || IsTrack(roads[other].Kind) != track) continue;
                    var q = ClosestOnSegment(end, a, b);
                    var d = (q - end).Length;
                    if (d < bestDistance) { bestDistance = d; best = q; }
                }
                // Already touching: nothing to add.
                return best is { } p && bestDistance > 1 ? p : null;
            }
        }

        foreach (var (r, atStart, target) in extensions)
        {
            if (atStart) roads[r].Points.Insert(0, target);
            else roads[r].Points.Add(target);
        }
    }

    private static bool IsTrack(string kind) => kind is "track" or "raceline";

    private sealed class SegmentGrid(double cell)
    {
        private readonly Dictionary<(long, long), List<(int, Vec3, Vec3)>> _cells = new();

        public void Add(int road, Vec3 a, Vec3 b)
        {
            var (x0, x1) = (Cell(Math.Min(a.X, b.X)), Cell(Math.Max(a.X, b.X)));
            var (y0, y1) = (Cell(Math.Min(a.Y, b.Y)), Cell(Math.Max(a.Y, b.Y)));
            for (var x = x0; x <= x1; x++)
            for (var y = y0; y <= y1; y++)
            {
                if (!_cells.TryGetValue((x, y), out var list)) _cells[(x, y)] = list = [];
                list.Add((road, a, b));
            }
        }

        public IEnumerable<(int Road, Vec3 A, Vec3 B)> Near(Vec3 p)
        {
            var (cx, cy) = (Cell(p.X), Cell(p.Y));
            for (var x = cx - 1; x <= cx + 1; x++)
            for (var y = cy - 1; y <= cy + 1; y++)
            {
                if (!_cells.TryGetValue((x, y), out var list)) continue;
                foreach (var item in list) yield return item;
            }
        }

        private long Cell(double v) => (long)Math.Floor(v / cell);
    }

    // ------------------------------------------------------------------ landscape widths

    /// <summary>Every landscape spline control point in world space with its half-width.</summary>
    private LandscapeIndex LandscapeWidths()
    {
        var index = new LandscapeIndex(LandscapeMatchDistance);
        for (var i = 0; i < World.Exports.Count; i++)
        {
            if (World.Exports[i].ExportType != "LandscapeSplineControlPoint") continue;
            var cp = World.Json(i);
            var outer = ObjectIndex(cp["Outer"]);
            var props = Props(cp);
            if (outer is null || props?["Location"] is not { } location) continue;
            var world = WorldTransform(outer.Value).Apply(Vec3.Of(location));
            index.Add(world, (double?)props["Width"] ?? LandscapeDefaultHalfWidth);
        }
        return index;
    }

    private sealed class LandscapeIndex(double cell)
    {
        private readonly Dictionary<(long, long), List<(Vec3 P, double HalfWidth)>> _cells = new();

        public void Add(Vec3 p, double halfWidth)
        {
            var key = ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell));
            if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = [];
            list.Add((p, halfWidth));
        }

        /// <summary>The median half-width of the control points nearest the road's own points.</summary>
        public double? HalfWidthNear(List<Vec3> road)
        {
            var widths = new List<double>();
            foreach (var p in road)
            {
                var (cx, cy) = ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell));
                double? best = null;
                var bestDistance = cell;
                for (var x = cx - 1; x <= cx + 1; x++)
                for (var y = cy - 1; y <= cy + 1; y++)
                {
                    if (!_cells.TryGetValue((x, y), out var list)) continue;
                    foreach (var (q, halfWidth) in list)
                    {
                        var dx = q.X - p.X;
                        var dy = q.Y - p.Y;
                        var d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < bestDistance) { bestDistance = d; best = halfWidth; }
                    }
                }
                if (best is { } w) widths.Add(w);
            }
            if (widths.Count == 0) return null;
            widths.Sort();
            return widths[widths.Count / 2];
        }
    }

    // ------------------------------------------------------------------ transforms

    private readonly Dictionary<int, Affine> _transforms = new();

    /// <summary>A scene component's world transform: its relative transform under its AttachParent chain.</summary>
    private Affine WorldTransform(int componentIndex)
    {
        if (_transforms.TryGetValue(componentIndex, out var cached)) return cached;
        var props = Props(World.Json(componentIndex));
        var local = Affine.FromRelative(props);
        var parent = ObjectIndex(props?["AttachParent"]);
        var world = parent is null ? local : WorldTransform(parent.Value).Then(local);
        _transforms[componentIndex] = world;
        return world;
    }

    /// <summary>Row-major 3x3 rotation-scale plus translation.</summary>
    private readonly record struct Affine(Vec3 Ax, Vec3 Ay, Vec3 Az, Vec3 T)
    {
        public Vec3 Apply(Vec3 p) => T + Ax * p.X + Ay * p.Y + Az * p.Z;

        /// <summary>This (parent) applied after <paramref name="child"/>.</summary>
        public Affine Then(Affine child) => new(Rotate(child.Ax), Rotate(child.Ay), Rotate(child.Az), Apply(child.T));

        private Vec3 Rotate(Vec3 v) => Ax * v.X + Ay * v.Y + Az * v.Z;

        /// <summary>UE's FRotationMatrix(Pitch, Yaw, Roll) x RelativeScale3D, translated by RelativeLocation.</summary>
        public static Affine FromRelative(JObject? props)
        {
            var rot = props?["RelativeRotation"];
            var pitch = Deg((double?)rot?["Pitch"]);
            var yaw = Deg((double?)rot?["Yaw"]);
            var roll = Deg((double?)rot?["Roll"]);
            var (sp, cp) = Math.SinCos(pitch);
            var (sy, cy) = Math.SinCos(yaw);
            var (sr, cr) = Math.SinCos(roll);
            var scale = props?["RelativeScale3D"] is { } s ? Vec3.Of(s) : new Vec3(1, 1, 1);
            var ax = new Vec3(cp * cy, cp * sy, sp) * scale.X;
            var ay = new Vec3(sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp) * scale.Y;
            var az = new Vec3(-(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp) * scale.Z;
            var t = props?["RelativeLocation"] is { } l ? Vec3.Of(l) : default;
            return new Affine(ax, ay, az, t);
        }

        private static double Deg(double? d) => (d ?? 0) * Math.PI / 180;
    }

    // ------------------------------------------------------------------ helpers

    private static double DistanceToSegment(Vec3 p, Vec3 a, Vec3 b) => (ClosestOnSegment(p, a, b) - p).Length;

    private static Vec3 ClosestOnSegment(Vec3 p, Vec3 a, Vec3 b)
    {
        var ab = b - a;
        var len2 = ab.Dot(ab);
        if (len2 == 0) return a;
        var t = Math.Clamp((p - a).Dot(ab) / len2, 0, 1);
        return a + ab * t;
    }


    private static JObject? Props(JObject? obj) => obj?["Properties"] as JObject;

    private static int? ObjectIndex(JToken? objectPath)
    {
        var path = (string?)objectPath?["ObjectPath"];
        var dot = path?.LastIndexOf('.') ?? -1;
        return dot >= 0 && int.TryParse(path![(dot + 1)..], out var index) ? index : null;
    }
}

public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 Of(JToken? t) => new((double?)t?["X"] ?? 0, (double?)t?["Y"] ?? 0, (double?)t?["Z"] ?? 0);
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Dot(Vec3 o) => X * o.X + Y * o.Y + Z * o.Z;
    public double Length => Math.Sqrt(Dot(this));
    public static Vec3 Lerp(Vec3 a, Vec3 b, double t) => a + (b - a) * t;
}
