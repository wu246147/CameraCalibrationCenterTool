using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media.Media3D;

namespace CameraCenterTool;

/// <summary>
/// 刚体坐标系在参考系中的位姿。原点以米表示，三个基向量按右手系排列，
/// 作为将局部点或方向变换到参考系时的旋转矩阵列向量。
/// </summary>
/// <param name="Origin">局部坐标系原点在参考系中的位置，单位为米。</param>
/// <param name="XAxis">局部 +X 在参考系中的单位方向。</param>
/// <param name="YAxis">局部 +Y 在参考系中的单位方向。</param>
/// <param name="ZAxis">局部 +Z 在参考系中的单位方向。</param>
internal readonly record struct Pose(Vector3D Origin, Vector3D XAxis, Vector3D YAxis, Vector3D ZAxis)
{
    /// <summary>
    /// 按 HALCON f 0 的角度定义构造刚体位姿，旋转矩阵为 Rx × Ry × Rz。
    /// </summary>
    /// <param name="origin">局部原点在参考系中的有限坐标，单位为米。</param>
    /// <param name="angles">分别绕 X、Y、Z 的有限角度，单位为度，可带符号。</param>
    /// <returns>与输入角度和原点等价的位姿。</returns>
    public static Pose FromHalcon(Vector3D origin, Vector3D angles)
    {
        Vector3D radians = angles * (Math.PI / 180);
        var (sinX, cosX) = Math.SinCos(radians.X);
        var (sinY, cosY) = Math.SinCos(radians.Y);
        var (sinZ, cosZ) = Math.SinCos(radians.Z);

        return new Pose(origin,
            new Vector3D(cosY * cosZ, cosX * sinZ + sinX * sinY * cosZ, sinX * sinZ - cosX * sinY * cosZ),
            new Vector3D(-cosY * sinZ, cosX * cosZ - sinX * sinY * sinZ, sinX * cosZ + cosX * sinY * sinZ),
            new Vector3D(sinY, -sinX * cosY, cosX * cosY));
    }

    /// <summary>
    /// 把位姿表示到目标参考系，平移先减去目标原点，再用目标旋转矩阵的转置
    /// 变换平移和三个轴方向。
    /// </summary>
    /// <param name="reference">与本位姿共享同一原始参考系的目标参考位姿。</param>
    /// <returns>本位姿在目标参考系中的表示，平移单位仍为米。</returns>
    public Pose InFrame(Pose reference)
    {
        return new Pose(
            reference.ProjectDirection(Origin - reference.Origin),
            reference.ProjectDirection(XAxis),
            reference.ProjectDirection(YAxis),
            reference.ProjectDirection(ZAxis));
    }

    /// <summary>
    /// 从正交基反解 HALCON f 0 的欧拉角。当 Y 接近 ±90° 时固定 Z 角为零，
    /// 将剩余的旋转归入 X 角，得到等价的姿态表示。
    /// </summary>
    /// <returns>X、Y、Z 欧拉角，单位为度，范围为 [0, 360)。</returns>
    public Vector3D ToHalconAngles()
    {
        double cosY = Math.Sqrt(XAxis.X * XAxis.X + YAxis.X * YAxis.X);
        double y = Math.Atan2(ZAxis.X, cosY);
        double x = cosY > 1e-12 ? Math.Atan2(-ZAxis.Y, ZAxis.Z) : Math.Atan2(YAxis.Z, YAxis.Y);
        double z = cosY > 1e-12 ? Math.Atan2(-YAxis.X, XAxis.X) : 0;
        return new Vector3D(ToPositiveDegrees(x), ToPositiveDegrees(y), ToPositiveDegrees(z));
    }

    /// <summary>
    /// 用正交基的转置将原参考系中的方向向量分解到当前局部坐标系。
    /// </summary>
    /// <param name="direction">原参考系中的方向或位移，投影时保留其量纲。</param>
    /// <returns>向量在局部 X、Y、Z 上的分量。</returns>
    private Vector3D ProjectDirection(Vector3D direction)
    {
        return new Vector3D(Vector3D.DotProduct(direction, XAxis),
            Vector3D.DotProduct(direction, YAxis), Vector3D.DotProduct(direction, ZAxis));
    }

    /// <summary>
    /// 将反三角函数给出的有符号弧度转换为 HALCON f 0 使用的度数。
    /// </summary>
    /// <param name="angle">待转换的角度，单位为弧度。</param>
    /// <returns>范围为 [0, 360) 的等价角度，零角度用正零表示。</returns>
    private static double ToPositiveDegrees(double angle)
    {
        double degrees = angle * (180 / Math.PI);
        if (degrees < 0)
        {
            degrees += 360;
        }

        return degrees == 0 || degrees >= 360 ? 0 : degrees;
    }
}

/// <summary>
/// 保存一次完整加载得到的四个相机外参和中心外参。所有位姿均以 Cam1
/// 为参考系。相机按 Cam1、Cam2、Cam3、Cam4 排列，构造后可跨线程读取。
/// </summary>
internal sealed class CameraRig
{
    /// <summary>原始相机外参，列表索引 0 至 3 分别对应 Cam1 至 Cam4。</summary>
    public IReadOnlyList<Pose> Cameras { get; }

    /// <summary>以四个相机原点的平均值为原点、对角线叉积为法向的中心外参。</summary>
    public Pose Center { get; }

    /// <summary>
    /// 持有本次加载创建的相机位姿，并发布只读列表，防止界面改写标定结果。
    /// </summary>
    /// <param name="cameras">包含四个相机位姿的私有数组，由加载方法创建并转交。</param>
    /// <param name="center">从这四个相机原点计算出的中心位姿。</param>
    private CameraRig(Pose[] cameras, Pose center)
    {
        Cameras = Array.AsReadOnly(cameras);
        Center = center;
    }

    /// <summary>
    /// 依次异步读取四个相机的外参，所有输入有效并且中心坐标系可构造时才返回结果。
    /// </summary>
    /// <param name="directory">包含 Cam1 至 Cam4 子目录的相机组目录，可以使用绝对路径。</param>
    /// <param name="cancellationToken">路径变更或关窗时取消这一轮读取。</param>
    /// <returns>四个相机及中心在 Cam1 下的完整标定结果。</returns>
    /// <exception cref="IOException">输入文件缺失或不可读取。</exception>
    /// <exception cref="InvalidDataException">文件内容不受支持或两个对角线无法确定平面。</exception>
    /// <exception cref="UnauthorizedAccessException">当前用户无权读取输入。</exception>
    /// <exception cref="OperationCanceledException">读取已取消。</exception>
    public static async Task<CameraRig> LoadAsync(string directory, CancellationToken cancellationToken)
    {
        var cameras = new Pose[4];
        for (int i = 0; i < cameras.Length; i++)
        {
            string path = Path.Combine(directory, $"Cam{i + 1}", "CamInCam1.dat");
            string[] lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
            cameras[i] = ReadPose(lines, path);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new CameraRig(cameras, ComputeCenter(cameras));
    }

    /// <summary>
    /// 按 HALCON f 0 文本格式导出中心外参。先将完整内容写入同目录的临时文件，
    /// 写入成功后再替换目标文件，避免导出中途破坏已有外参。
    /// </summary>
    /// <param name="path">由保存对话框确认的目标文件路径，可覆盖已有文件。</param>
    /// <returns>完成文件写入和替换后结束的任务。</returns>
    /// <exception cref="IOException">临时文件写入或目标文件替换失败。</exception>
    /// <exception cref="UnauthorizedAccessException">当前用户无权写入目标位置。</exception>
    public async Task SaveCenterAsync(string path)
    {
        Vector3D r = Center.ToHalconAngles();
        Vector3D t = Center.Origin;
        string text = string.Join(Environment.NewLine,
            "# Used representation type:", "f 0",
            "# Rotation angles [deg]:", FormattableString.Invariant($"r {r.X:G17} {r.Y:G17} {r.Z:G17}"),
            "# Translation vector (x y z [m]):", FormattableString.Invariant($"t {t.X:G17} {t.Y:G17} {t.Z:G17}"), "");

        string tempPath = Path.Combine(Path.GetDirectoryName(path)!, $".center-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(tempPath, text, new UTF8Encoding(false)).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("无法清理导出临时文件 {0}：{1}", tempPath, ex.Message);
            }
        }
    }

    /// <summary>
    /// 从 f、r、t 三条记录解析位姿，容许空行、注释和任意空白分隔符。
    /// 角度按度读取，平移按米读取，全程使用与系统区域设置无关的数字格式。
    /// </summary>
    /// <param name="lines">文件按行读取的文本，必须各包含一条 f、r、t 记录。</param>
    /// <param name="path">用于定位错误的源文件路径。</param>
    /// <returns>该相机在 Cam1 坐标系下的位姿。</returns>
    /// <exception cref="InvalidDataException">记录缺失、重复、数值无效或位姿类型不是 f 0。</exception>
    private static Pose ReadPose(string[] lines, string path)
    {
        bool hasFormat = false;
        Vector3D? angles = null;
        Vector3D? origin = null;
        for (int i = 0; i < lines.Length; i++)
        {
            string[] fields = lines[i].Split('#', 2)[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0)
            {
                continue;
            }

            switch (fields[0])
            {
                case "f" when fields.Length == 2 && !hasFormat:
                    if (fields[1] != "0")
                    {
                        throw new InvalidDataException($"{path} 第 {i + 1} 行的姿态类型为 f {fields[1]}，当前支持 HALCON f 0。");
                    }

                    hasFormat = true;
                    break;
                case "r" when fields.Length == 4 && angles is null:
                    angles = ReadVector(fields, path, i + 1);
                    break;
                case "t" when fields.Length == 4 && origin is null:
                    origin = ReadVector(fields, path, i + 1);
                    break;
                default:
                    throw new InvalidDataException($"{path} 第 {i + 1} 行的记录无效或重复。");
            }
        }

        if (!hasFormat || angles is null || origin is null)
        {
            throw new InvalidDataException($"{path} 必须含有 f、r 和 t 三条记录。");
        }

        return Pose.FromHalcon(origin.Value, angles.Value);
    }

    /// <summary>
    /// 解析 r 或 t 记录的三个分量并拒绝非有限数值。
    /// </summary>
    /// <param name="fields">四个字段，首项为记录标记，后三项依次为 X、Y、Z。</param>
    /// <param name="path">用于错误信息的源文件路径。</param>
    /// <param name="lineNumber">记录在源文件中的行号，从 1 开始。</param>
    /// <returns>保持记录原有单位的三维向量。</returns>
    /// <exception cref="InvalidDataException">有分量无法按标准十进制或科学记数法解析，或数值非有限。</exception>
    private static Vector3D ReadVector(string[] fields, string path, int lineNumber)
    {
        if (double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
            double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
            double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            return new Vector3D(x, y, z);
        }

        throw new InvalidDataException($"{path} 第 {lineNumber} 行应包含三个有限数值。");
    }

    /// <summary>
    /// 以四点平均值为原点，以 Cam2 到 Cam4 为 +X，用两条对角线的叉积确定
    /// +Z，再用 +Z × +X 构成右手系。法向优先朝向 Cam1 的 +Z。
    /// </summary>
    /// <param name="cameras">按 Cam1 至 Cam4 排列的四个位姿，原点均以 Cam1 为参考、单位为米。</param>
    /// <returns>中心坐标系到 Cam1 的位姿，原点位于平面上。</returns>
    /// <exception cref="InvalidDataException">对角线重合、接近平行或相机坐标的量级无法计算。</exception>
    private static Pose ComputeCenter(Pose[] cameras)
    {
        Vector3D origin = cameras[0].Origin / 4 + cameras[1].Origin / 4 +
                          cameras[2].Origin / 4 + cameras[3].Origin / 4;
        if (!double.IsFinite(origin.Length) || cameras.Any(camera => !double.IsFinite((camera.Origin - origin).Length)))
        {
            throw new InvalidDataException("相机原点超过可计算的坐标范围。");
        }

        Vector3D x = cameras[3].Origin - cameras[1].Origin;
        Vector3D diagonal = cameras[2].Origin - cameras[0].Origin;
        double xLength = x.Length;
        double diagonalLength = diagonal.Length;
        double scale = Math.Max(xLength, diagonalLength);
        if (!double.IsFinite(scale) || scale == 0 || Math.Min(xLength, diagonalLength) <= scale * 1e-8)
        {
            throw new InvalidDataException("相机对角线过短或坐标范围无效，无法确定中心姿态。");
        }

        x /= xLength;
        Vector3D z = Vector3D.CrossProduct(x, diagonal / diagonalLength);
        double zLength = z.Length;
        if (zLength < 1e-8)
        {
            throw new InvalidDataException("两条相机对角线近似平行，无法确定平面法向。");
        }

        z /= z.Z < 0 ? -zLength : zLength;
        return new Pose(origin, x, Vector3D.CrossProduct(z, x), z);
    }
}
