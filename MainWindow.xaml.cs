using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CameraCenterTool;

/// <summary>
/// 相机中心计算工具的主窗口。负责目录选择、异步加载、结果和三维视图绑定，
/// 以及经过用户确认的导出操作。所有界面状态都在 WPF 界面线程更新。
/// </summary>
public partial class MainWindow : Window
{
    private CancellationTokenSource? pendingLoad;
    private CameraRig? rig;
    private string? loadedDirectory;
    private bool saving;
    private bool closed;

    /// <summary>
    /// 初始化界面及事件绑定，窗口可见后再开始读取默认标定目录。
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 在窗口关闭时取消未完成的读取，避免异步结果回写到已关闭的控件。
    /// </summary>
    /// <param name="e">WPF 提供的关闭事件参数。</param>
    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        pendingLoad?.Cancel();
        base.OnClosed(e);
    }

    /// <summary>窗口加载完成后，立即读取当前输入框中的默认目录。</summary>
    /// <param name="sender">触发加载事件的窗口。</param>
    /// <param name="e">WPF 提供的加载事件参数。</param>
    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        await LoadDirectoryAsync(TimeSpan.Zero);
    }

    /// <summary>延迟读取编辑后的目录，让连续输入只提交最后一次读取。</summary>
    /// <param name="sender">触发事件的目录文本框。</param>
    /// <param name="e">本次文本变更的事件参数。</param>
    private async void DirectoryChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            await LoadDirectoryAsync(TimeSpan.FromMilliseconds(450));
        }
    }

    /// <summary>在目录文本框内按回车时，立即读取当前输入。</summary>
    /// <param name="sender">接收按键的目录文本框。</param>
    /// <param name="e">按键信息，处理回车时标记为已处理。</param>
    private async void DirectoryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await LoadDirectoryAsync(TimeSpan.Zero);
        }
    }

    /// <summary>按当前目录重新读取外参，便于标定文件更新后刷新结果。</summary>
    /// <param name="sender">读取按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private async void Reload(object sender, RoutedEventArgs e)
    {
        await LoadDirectoryAsync(TimeSpan.Zero);
    }

    /// <summary>弹出文件夹选择框，确认后将路径写回文本框并触发自动读取。</summary>
    /// <param name="sender">选择目录按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private void BrowseDirectory(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 Cam1 至 Cam4 的相机组目录",
            InitialDirectory = loadedDirectory ?? ""
        };
        if (dialog.ShowDialog(this) == true)
        {
            DirectoryInput.Text = dialog.FolderName;
        }
    }

    /// <summary>
    /// 取消上一轮读取，并用当前目录的完整结果更新视图。路径变更后立即撤销旧结果的
    /// 导出资格，避免误存旧标定。只在本轮读取仍有效时提交结果或显示错误。
    /// </summary>
    /// <param name="delay">开始读取前的等待时间，按钮与回车传零，文本编辑传防抖时间。</param>
    /// <returns>读取完成、出错已报告或请求已取消后结束的任务。</returns>
    private async Task LoadDirectoryAsync(TimeSpan delay)
    {
        pendingLoad?.Cancel();
        using var request = new CancellationTokenSource();
        pendingLoad = request;
        rig = null;
        loadedDirectory = null;
        UpdateResults();

        string path = DirectoryInput.Text.Trim().Trim('"');
        try
        {
            if (path.Length == 0)
            {
                SetStatus("请输入包含 Cam1 至 Cam4 的相机组目录。");
                return;
            }

            SetStatus("等待读取四台相机的外参…");
            await Task.Delay(delay, request.Token);
            string directory = Path.GetFullPath(path);
            CameraRig result = await CameraRig.LoadAsync(directory, request.Token);
            request.Token.ThrowIfCancellationRequested();
            loadedDirectory = directory;
            rig = result;
            UpdateResults();
            SetStatus("已读取 Cam1 至 Cam4，并计算中心姿态。");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // 新路径或关窗取消了当前读取，无需覆盖新请求的状态。
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or
                                   UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!request.IsCancellationRequested)
            {
                SetStatus($"读取失败。{ex.Message}", error: true);
            }
        }
        finally
        {
            if (ReferenceEquals(pendingLoad, request))
            {
                pendingLoad = null;
            }
        }
    }

    /// <summary>
    /// 用同一个加载结果刷新中心数值、三维视图和导出按钮。界面平移显示毫米，
    /// 文件导出仍使用 HALCON 的米。
    /// </summary>
    private void UpdateResults()
    {
        if (rig is { } current)
        {
            var translation = current.Center.Origin * 1000;
            var rotation = current.Center.ToHalconAngles();
            var normal = current.Center.ZAxis;
            TranslateX.Text = FormattableString.Invariant($"{translation.X:F3}");
            TranslateY.Text = FormattableString.Invariant($"{translation.Y:F3}");
            TranslateZ.Text = FormattableString.Invariant($"{translation.Z:F3}");
            RotateX.Text = FormattableString.Invariant($"{rotation.X:F3}");
            RotateY.Text = FormattableString.Invariant($"{rotation.Y:F3}");
            RotateZ.Text = FormattableString.Invariant($"{rotation.Z:F3}");
            NormalValue.Text = FormattableString.Invariant($"({normal.X:F5}, {normal.Y:F5}, {normal.Z:F5})");
        }
        else
        {
            TranslateX.Text = TranslateY.Text = TranslateZ.Text = "—";
            RotateX.Text = RotateY.Text = RotateZ.Text = NormalValue.Text = "—";
        }

        View.ShowRig(rig);
        SaveButton.IsEnabled = rig is not null && !saving;
    }

    /// <summary>
    /// 询问导出位置并保存点选时的中心结果。用户取消时不写文件，写入期间防止重复保存。
    /// </summary>
    /// <param name="sender">保存外参按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private async void SaveCenter(object sender, RoutedEventArgs e)
    {
        if (rig is not { } snapshot || saving)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存中心外参",
            FileName = "CenterInCam.dat",
            InitialDirectory = loadedDirectory ?? "",
            Filter = "HALCON 位姿文件 (*.dat)|*.dat",
            DefaultExt = ".dat",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            await snapshot.SaveCenterAsync(dialog.FileName);
            if (!closed && ReferenceEquals(rig, snapshot))
            {
                SetStatus($"已保存外参至 {dialog.FileName}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!closed && ReferenceEquals(rig, snapshot))
            {
                SetStatus($"保存失败。{ex.Message}", error: true);
            }
        }
        finally
        {
            saving = false;
            if (!closed)
            {
                SaveButton.IsEnabled = rig is not null;
            }
        }
    }

    /// <summary>更新状态栏文字，发生读取或保存错误时使用错误颜色。</summary>
    /// <param name="message">用于反馈给用户的简体中文状态文本。</param>
    /// <param name="error">为真时用错误颜色显示该消息。</param>
    private void SetStatus(string message, bool error = false)
    {
        Status.Text = message;
        Status.Foreground = (Brush)FindResource(error ? "Failure" : "Muted");
    }

    /// <summary>设置同时观察平面与法向的立体视图。</summary>
    /// <param name="sender">立体按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private void ShowOblique(object sender, RoutedEventArgs e) => View.SetView(.52, .57);

    /// <summary>从中心 +Z 侧正视相机平面，观察四个相机在平面内的分布。</summary>
    /// <param name="sender">正视平面按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private void ShowFront(object sender, RoutedEventArgs e) => View.SetView(0, 0);

    /// <summary>沿相机平面侧视，使平面在屏幕上呈水平并让正法向朝上。</summary>
    /// <param name="sender">沿平面看按钮。</param>
    /// <param name="e">点击事件参数。</param>
    private void ShowEdge(object sender, RoutedEventArgs e) => View.SetView(Math.PI / 2, .35, -Math.PI / 2);
}
