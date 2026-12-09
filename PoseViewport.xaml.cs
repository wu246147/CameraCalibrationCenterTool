using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace CameraCenterTool;

/// <summary>
/// 在中心坐标系中显示相机轴、参考平面和法向的 WPF 三维视图。几何按相机组
/// 的半径缩放到统一的场景范围，标签始终使用真实毫米值。几何对象和交互状态
/// 由控件持有，仅在 WPF 界面线程使用。
/// </summary>
public partial class PoseViewport : UserControl
{
    private static readonly Vector3D Up = new(0, 1, 0);
    private static readonly Vector3D UnitX = new(1, 0, 0);
    private static readonly Vector3D UnitZ = new(0, 0, 1);
    private static readonly Material AxisX = MakeMaterial(Color.FromRgb(255, 137, 135));
    private static readonly Material AxisY = MakeMaterial(Color.FromRgb(119, 216, 163));
    private static readonly Material AxisZ = MakeMaterial(Color.FromRgb(112, 188, 255));
    private static readonly Material Normal = MakeMaterial(Color.FromRgb(202, 170, 255));
    private static readonly Material Plane = MakeMaterial(Color.FromArgb(47, 166, 142, 224));
    private static readonly Material Edges = MakeMaterial(Color.FromRgb(101, 95, 152));
    private static readonly Material Projection = MakeMaterial(Color.FromRgb(160, 172, 192));
    private static readonly Material CameraOrigin = MakeMaterial(Color.FromRgb(234, 242, 248));
    private readonly List<(Vector3D Position, Border Label)> labels = [];
    private Point? lastDragPoint;
    private double yaw = .52;
    private double pitch = .57;
    private double roll;
    private double zoom = 1;

    /// <summary>
    /// 创建正交视图、照明与屏幕标签层。未加载相机组时显示空视图提示。
    /// </summary>
    public PoseViewport()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 以加载的中心位姿为参考系重建场景。相机保留其相对于 Z=0 平面的实际偏离，
    /// 平面边界取四个相机原点的投影，中心 +Z 同时是平面法向。
    /// </summary>
    /// <param name="rig">要显示的相机组。传入空值会清除几何和标签。</param>
    internal void ShowRig(CameraRig? rig)
    {
        labels.Clear();
        Labels.Children.Clear();
        Geometry.Content = null;
        EmptyMessage.Visibility = rig is null ? Visibility.Visible : Visibility.Collapsed;
        if (rig is null)
        {
            return;
        }

        Pose[] local = rig.Cameras.Select(camera => camera.InFrame(rig.Center)).ToArray();
        double radius = local.Max(camera => camera.Origin.Length);
        Vector3D[] positions = local.Select(camera => camera.Origin / radius).ToArray();
        Vector3D[] planePoints = positions.Select(p => new Vector3D(p.X, p.Y, 0)).ToArray();
        var world = new Model3DGroup();
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3D position = positions[i];
            AddTube(world, planePoints[i], position, .004, .004, Projection);
            AddOrigin(world, position, .018, CameraOrigin);
            AddArrow(world, position, local[i].XAxis * .27, AxisX);
            AddArrow(world, position, local[i].YAxis * .27, AxisY);
            AddArrow(world, position, local[i].ZAxis * .27, AxisZ);
            AddLabel(position, $"Cam{i + 1}", FormattableString.Invariant($"Z {(local[i].Origin.Z * 1000):+0.000;-0.000;0.000} mm"));
        }

        AddOrigin(world, default, .024, Normal);
        AddArrow(world, default, UnitX * .36, AxisX);
        AddArrow(world, default, Up * .36, AxisY);
        AddArrow(world, default, UnitZ * .65, Normal);
        AddLabel(default, "中心", null);
        AddPlane(world, planePoints);
        world.Freeze();
        Geometry.Content = world;
        UpdateCamera();
    }

    /// <summary>
    /// 设置可从主窗口选择的预设视角，并回到适合完整显示四个相机的缩放比例。
    /// </summary>
    /// <param name="newYaw">绕场景 Y 方向的方位角，单位为弧度。</param>
    /// <param name="newPitch">相对于水平观察方向的抬升角，范围为 [-π/2, π/2]，单位为弧度。</param>
    /// <param name="newRoll">绕观察方向的屏幕旋转量，单位为弧度，默认无旋转。</param>
    internal void SetView(double newYaw, double newPitch, double newRoll = 0)
    {
        yaw = newYaw;
        pitch = newPitch;
        roll = newRoll;
        zoom = 1;
        UpdateCamera();
    }

    /// <summary>
    /// 生成冻结的双面模型可用材质，使每帧相机转动时只需更新观察参数。
    /// </summary>
    /// <param name="color">材质颜色及透明度。</param>
    /// <returns>可供不同模型共享的冻结材质。</returns>
    private static Material MakeMaterial(Color color)
    {
        var material = new DiffuseMaterial(new SolidColorBrush(color));
        material.Freeze();
        return material;
    }

    /// <summary>
    /// 按极角排列平面内的四个相机投影，绘制半透明平面、外轮廓和两条对角线。
    /// 平面最后加入场景，便于观察略低于该平面的相机原点。
    /// </summary>
    /// <param name="world">接收平面和线段模型的场景容器。</param>
    /// <param name="points">按 Cam1 至 Cam4 排列的四个投影点，场景单位且 Z 为零。</param>
    private static void AddPlane(Model3DGroup world, Vector3D[] points)
    {
        AddTube(world, points[0], points[2], .003, .003, Edges);
        AddTube(world, points[1], points[3], .003, .003, Edges);

        Vector3D[] boundary = points.OrderBy(p => Math.Atan2(p.Y, p.X)).ToArray();
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(default);
        for (int i = 0; i < boundary.Length; i++)
        {
            mesh.Positions.Add((Point3D)boundary[i]);
            AddTube(world, boundary[i], boundary[(i + 1) % boundary.Length], .005, .005, Edges);
            mesh.TriangleIndices.Add(0);
            mesh.TriangleIndices.Add(i + 1);
            mesh.TriangleIndices.Add((i + 1) % boundary.Length + 1);
        }

        world.Children.Add(new GeometryModel3D(mesh, Plane) { BackMaterial = Plane });
    }

    /// <summary>
    /// 以细杆和锥形尖端绘制一个正向坐标轴。箭尾为坐标系原点，箭尖位于给定方向的末端。
    /// </summary>
    /// <param name="world">接收箭杆和箭尖的场景容器。</param>
    /// <param name="origin">箭尾的位置，使用归一化场景单位。</param>
    /// <param name="direction">从箭尾指向箭尖的非零向量，长度决定绘制长度。</param>
    /// <param name="material">箭头材质，用于区分各个坐标轴和法向。</param>
    private static void AddArrow(Model3DGroup world, Vector3D origin, Vector3D direction, Material material)
    {
        Vector3D tip = origin + direction;
        Vector3D shaftEnd = origin + direction * (1 - .046 / direction.Length);
        AddTube(world, origin, shaftEnd, .009, .009, material);
        AddTube(world, shaftEnd, tip, .024, 0, material);
    }

    /// <summary>
    /// 在坐标系原点放置双锥标记，从正视和侧视方向都具有可见的投影。
    /// </summary>
    /// <param name="world">接收标记模型的场景容器。</param>
    /// <param name="position">标记中心，使用归一化场景单位。</param>
    /// <param name="radius">标记半径及半高，必须为正。</param>
    /// <param name="material">区分相机和中心标记的材质。</param>
    private static void AddOrigin(Model3DGroup world, Vector3D position, double radius, Material material)
    {
        AddTube(world, position - UnitZ * radius, position, 0, radius, material);
        AddTube(world, position, position + UnitZ * radius, radius, 0, material);
    }

    /// <summary>
    /// 生成连接两个三维点的圆管或锥面。方向太短时跳过，以免为已落在平面上的相机
    /// 生成无效的投影线。
    /// </summary>
    /// <param name="world">接收网格模型的场景容器。</param>
    /// <param name="start">第一端中心，使用归一化场景单位。</param>
    /// <param name="end">第二端中心，使用归一化场景单位。</param>
    /// <param name="startRadius">第一端半径，零表示锥尖。</param>
    /// <param name="endRadius">第二端半径，零表示锥尖。</param>
    /// <param name="material">模型正反面共享的材质。</param>
    private static void AddTube(Model3DGroup world, Vector3D start, Vector3D end,
        double startRadius, double endRadius, Material material)
    {
        Vector3D axis = end - start;
        if (axis.LengthSquared < 1e-14)
        {
            return;
        }

        axis.Normalize();
        Vector3D side = Vector3D.CrossProduct(axis, Math.Abs(axis.Z) > .9 ? UnitX : UnitZ);
        side.Normalize();
        Vector3D up = Vector3D.CrossProduct(axis, side);
        var mesh = new MeshGeometry3D();
        const int segments = 10;
        for (int i = 0; i < segments; i++)
        {
            var (sin, cos) = Math.SinCos(i * (2 * Math.PI / segments));
            Vector3D radial = side * cos + up * sin;
            mesh.Positions.Add((Point3D)(start + radial * startRadius));
            mesh.Positions.Add((Point3D)(end + radial * endRadius));
        }

        for (int i = 0; i < segments; i++)
        {
            int current = i * 2;
            int next = (i + 1) % segments * 2;
            if (startRadius > 0)
            {
                mesh.TriangleIndices.Add(current);
                mesh.TriangleIndices.Add(next);
                mesh.TriangleIndices.Add(current + 1);
            }

            if (endRadius > 0)
            {
                mesh.TriangleIndices.Add(current + 1);
                mesh.TriangleIndices.Add(next);
                mesh.TriangleIndices.Add(next + 1);
            }
        }

        world.Children.Add(new GeometryModel3D(mesh, material) { BackMaterial = material });
    }

    /// <summary>
    /// 给三维原点添加一个保持水平的屏幕标签。相机标签可附带原点到参考平面的有符号距离。
    /// </summary>
    /// <param name="position">标签锚点，使用归一化场景单位。</param>
    /// <param name="title">相机名或中心名。</param>
    /// <param name="detail">附加数值及其单位，传空值时只显示名称。</param>
    private void AddLabel(Vector3D position, string title, string? detail)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = Brushes.WhiteSmoke });
        if (detail is not null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = detail, FontSize = 11, FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(181, 200, 217))
            });
        }

        var label = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 3, 6, 3),
            Background = new SolidColorBrush(Color.FromArgb(225, 20, 28, 39)),
            Child = stack
        };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Labels.Children.Add(label);
        labels.Add((position, label));
    }

    /// <summary>
    /// 根据当前旋转和缩放状态更新正交相机，用同一组屏幕基投影文字锚点，
    /// 使相机标签在拖动或窗口尺寸变化时跟随几何。
    /// </summary>
    private void UpdateCamera()
    {
        double width = Surface.ActualWidth;
        double height = Surface.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var (sinYaw, cosYaw) = Math.SinCos(yaw);
        var (sinPitch, cosPitch) = Math.SinCos(pitch);
        var (sinRoll, cosRoll) = Math.SinCos(roll);
        var flat = new Vector3D(sinYaw, 0, cosYaw);
        var baseRight = new Vector3D(cosYaw, 0, -sinYaw);
        Vector3D toward = flat * cosPitch + Up * sinPitch;
        Vector3D baseUp = Up * cosPitch - flat * sinPitch;
        Vector3D right = baseRight * cosRoll - baseUp * sinRoll;
        Vector3D up = baseRight * sinRoll + baseUp * cosRoll;

        Camera.Position = (Point3D)(toward * 6);
        Camera.LookDirection = -toward * 6;
        Camera.UpDirection = up;
        Camera.Width = 2.65 * Math.Max(1, width / height) / zoom;
        double scale = width / Camera.Width;
        var occupied = new List<Rect>(labels.Count);
        foreach (var (position, label) in labels)
        {
            double x = width / 2 + Vector3D.DotProduct(position, right) * scale;
            double y = height / 2 - Vector3D.DotProduct(position, up) * scale;
            label.Visibility = x >= 0 && x <= width && y >= 0 && y <= height
                ? Visibility.Visible : Visibility.Collapsed;
            if (label.Visibility == Visibility.Visible)
            {
                Point location = PlaceLabel(x, y, label.DesiredSize, new Size(width, height), occupied);
                Canvas.SetLeft(label, location.X);
                Canvas.SetTop(label, location.Y);
            }
        }
    }

    /// <summary>
    /// 在锚点附近安排文字，优先使用靠视图外侧的空位，减少相机投影重叠时的标签遮挡。
    /// </summary>
    /// <param name="x">锚点的水平屏幕坐标，单位为 DIP。</param>
    /// <param name="y">锚点的垂直屏幕坐标，单位为 DIP。</param>
    /// <param name="size">标签测量后的宽度与高度，单位为 DIP。</param>
    /// <param name="surface">屏幕投影区域的尺寸，单位为 DIP。</param>
    /// <param name="occupied">已有标签区域，函数会记录本次选定的区域。</param>
    /// <returns>标签左上角坐标，单位为 DIP。</returns>
    private static Point PlaceLabel(double x, double y, Size size, Size surface, List<Rect> occupied)
    {
        double near = x >= surface.Width / 2 ? 10 : -10 - size.Width;
        double far = near > 0 ? -10 - size.Width : 10;
        Point[] offsets =
        [
            new(near, -size.Height / 2), new(far, -size.Height / 2),
            new(near, 10), new(far, 10), new(near, -10 - size.Height), new(far, -10 - size.Height)
        ];

        Rect best = Rect.Empty;
        int bestOverlap = int.MaxValue;
        foreach (Point offset in offsets)
        {
            var candidate = new Rect(Math.Clamp(x + offset.X, 0, Math.Max(0, surface.Width - size.Width)),
                Math.Clamp(y + offset.Y, 0, Math.Max(0, surface.Height - size.Height)), size.Width, size.Height);
            int overlaps = occupied.Count(previous => previous.IntersectsWith(candidate));
            if (overlaps < bestOverlap)
            {
                best = candidate;
                bestOverlap = overlaps;
                if (overlaps == 0)
                {
                    break;
                }
            }
        }

        occupied.Add(best);
        return best.Location;
    }

    /// <summary>改变窗口尺寸时重新计算相机宽度和标签坐标。</summary>
    /// <param name="sender">发生尺寸变化的视图容器。</param>
    /// <param name="e">本次调整的尺寸事件参数。</param>
    private void ViewportSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCamera();

    /// <summary>在已加载场景的视图内按下左键时捕获鼠标，开启围绕中心的旋转。</summary>
    /// <param name="sender">接收鼠标事件的视图容器。</param>
    /// <param name="e">左键事件参数，用于取得拖动起点。</param>
    private void BeginOrbit(object sender, MouseButtonEventArgs e)
    {
        if (Geometry.Content is not null && Surface.CaptureMouse())
        {
            lastDragPoint = e.GetPosition(Surface);
        }
    }

    /// <summary>
    /// 将鼠标增量映射到当前方位角和抬升角。限制抬升范围，避免拖动越过两极时视图翻转。
    /// </summary>
    /// <param name="sender">接收鼠标事件的视图容器。</param>
    /// <param name="e">移动事件参数，用于取得当前指针位置。</param>
    private void Orbit(object sender, MouseEventArgs e)
    {
        if (lastDragPoint is not { } previous)
        {
            return;
        }

        Point current = e.GetPosition(Surface);
        Vector delta = current - previous;
        yaw += delta.X * .009;
        pitch = Math.Clamp(pitch + delta.Y * .009, -1.55, 1.55);
        lastDragPoint = current;
        UpdateCamera();
    }

    /// <summary>释放左键后结束旋转并释放捕获的鼠标。</summary>
    /// <param name="sender">接收鼠标事件的视图容器。</param>
    /// <param name="e">左键释放事件参数。</param>
    private void EndOrbit(object sender, MouseButtonEventArgs e)
    {
        lastDragPoint = null;
        Surface.ReleaseMouseCapture();
    }

    /// <summary>鼠标捕获被系统移走时清除拖动起点。</summary>
    /// <param name="sender">失去捕获的视图容器。</param>
    /// <param name="e">本次丢失捕获的事件参数。</param>
    private void OrbitCaptureLost(object sender, MouseEventArgs e) => lastDragPoint = null;

    /// <summary>滚轮缩放以中心为锚点，限制缩放比例以保持视图可用。</summary>
    /// <param name="sender">接收滚轮事件的视图容器。</param>
    /// <param name="e">滚轮增量，处理后标记为已处理。</param>
    private void Zoom(object sender, MouseWheelEventArgs e)
    {
        if (Geometry.Content is not null)
        {
            zoom = Math.Clamp(zoom * Math.Pow(1.15, e.Delta / 120d), .55, 5);
            UpdateCamera();
            e.Handled = true;
        }
    }
}
