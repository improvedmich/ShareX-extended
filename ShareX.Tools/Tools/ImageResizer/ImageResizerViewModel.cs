#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShareX.HelpersLib;
using SkiaSharp;
using System.Collections.ObjectModel;
using System.Drawing;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using AvaloniaColor = Avalonia.Media.Color;

namespace ShareX.Tools;

public sealed partial class ImageResizerViewModel : ViewModelBase, IDisposable
{
    private readonly HashSet<string> _selectedImages = [];
    private CancellationTokenSource? _previewCancellationTokenSource;
    private int _previewVersion;
    private int _outputWidth;
    private int _outputHeight;
    private bool _isDisposed;

    public ObservableCollection<string> Images { get; } = [];

    [ObservableProperty]
    private string? _selectedImage;

    [ObservableProperty]
    private decimal _width = 1920;

    [ObservableProperty]
    private decimal _height = 1080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseCustomSize))]
    private decimal _scaleFactor = 1;

    [ObservableProperty]
    private int _scaleFactorIndex = 2;

    [ObservableProperty]
    private int _selectedResizeModeIndex = (int)ImageResizeMode.Fit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJpeg))]
    private int _selectedOutputFormatIndex;

    [ObservableProperty]
    private decimal _quality = 90;

    [ObservableProperty]
    private AvaloniaColor _backgroundColor = AvaloniaColor.FromRgb(255, 255, 255);

    [ObservableProperty]
    private string _outputFolderPath = string.Empty;

    [ObservableProperty]
    private string _outputFileName = "$filename_resized";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private AvaloniaBitmap? _previewImage;

    [ObservableProperty]
    private bool _isPreviewLoading;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string _message = string.Empty;

    public Func<Task<IReadOnlyList<string>?>>? SelectFilesRequested { get; set; }
    public Func<Task<string?>>? SelectOutputFolderRequested { get; set; }

    public IReadOnlyList<string> ResizeModeOptions { get; } =
    [
        Localization.Strings.ImageResizerWindow_Fill,
        Localization.Strings.ImageResizerWindow_Fit,
        Localization.Strings.ImageResizerWindow_Stretch
    ];

    private static readonly decimal[] ScaleFactorValues = [0.25m, 0.5m, 1m, 2m, 4m, 8m];

    public IReadOnlyList<string> ScaleFactorOptions { get; } =
    [
        "0.25×",
        "0.5×",
        "1×",
        "2×",
        "4×",
        "8×"
    ];

    public IReadOnlyList<string> OutputFormatOptions { get; } = ["PNG", "JPEG"];

    public bool HasImages => Images.Count > 0;
    public bool HasPreview => PreviewImage != null;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public bool IsJpeg => SelectedOutputFormatIndex == (int)ImageResizeOutputFormat.Jpeg;
    public bool CanRemove => _selectedImages.Count > 0 || SelectedImage != null;
    public bool CanResize => !IsBusy && HasImages && Width > 0 && Height > 0 &&
        Directory.Exists(OutputFolderPath) && !string.IsNullOrWhiteSpace(OutputFileName);
    public bool CanCopyToClipboard => !IsBusy && HasImages && Width > 0 && Height > 0;
    public decimal ScaleFactorValue => ScaleFactorValues[Math.Clamp(ScaleFactorIndex, 0, ScaleFactorValues.Length - 1)];
    public bool UseCustomSize => ScaleFactor == 1;
    public string ImageCountText => string.Format(Images.Count == 1
        ? Localization.Strings.ImageThumbnailerViewModel_One_image
        : Localization.Strings.ImageThumbnailerViewModel_Image_count, Images.Count);
    public string PreviewFilePath => SelectedImage ?? Images.FirstOrDefault() ?? string.Empty;
    public string PreviewSizeText => _outputWidth > 0 && _outputHeight > 0
        ? $"{_outputWidth} × {_outputHeight}"
        : $"{(int)Width} × {(int)Height}";

    [RelayCommand]
    private async Task AddAsync()
    {
        if (SelectFilesRequested != null)
        {
            AddFiles(await SelectFilesRequested());
        }
    }

    [RelayCommand]
    private async Task PasteFromClipboardAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            string[]? clipboardFiles = ClipboardHelpers.GetFileDropList();
            if (clipboardFiles != null)
            {
                string[] imageFiles = clipboardFiles.Where(FileHelpers.IsImageFile).ToArray();
                if (imageFiles.Length > 0)
                {
                    AddFiles(imageFiles);
                    return;
                }
            }

            using SKBitmap? image = ClipboardHelpers.GetImage();
            if (image == null)
            {
                Message = Localization.Strings.ImageResizerWindow_Clipboard_no_image;
                return;
            }

            string filePath = await Task.Run(() => SaveClipboardImage(image));
            if (string.IsNullOrWhiteSpace(OutputFolderPath))
            {
                OutputFolderPath = GetDefaultOutputFolder();
            }
            AddFiles([filePath]);
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(ImageResizerViewModel), "Failed to paste image from clipboard.", ex);
            Message = ex.Message;
        }
    }

    public void AddFiles(IEnumerable<string>? files)
    {
        if (files == null)
        {
            return;
        }

        foreach (string file in files.Where(File.Exists))
        {
            Images.Add(file);
            if (string.IsNullOrWhiteSpace(OutputFolderPath))
            {
                OutputFolderPath = Path.GetDirectoryName(file) ?? string.Empty;
            }
        }

        if (SelectedImage == null)
        {
            SelectedImage = Images.FirstOrDefault();
        }

        NotifyCollectionChanged();
    }

    public void SetSelectedImages(IEnumerable<string> files)
    {
        _selectedImages.Clear();
        foreach (string file in files)
        {
            _selectedImages.Add(file);
        }
        OnPropertyChanged(nameof(CanRemove));
    }

    [RelayCommand]
    private void Remove()
    {
        string[] files = _selectedImages.Count > 0
            ? _selectedImages.ToArray()
            : SelectedImage == null ? [] : [SelectedImage];

        foreach (string file in files)
        {
            Images.Remove(file);
        }

        _selectedImages.Clear();
        SelectedImage = Images.FirstOrDefault();
        NotifyCollectionChanged();
    }

    [RelayCommand]
    private async Task BrowseOutputFolderAsync()
    {
        if (SelectOutputFolderRequested == null)
        {
            return;
        }

        string? folder = await SelectOutputFolderRequested();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            OutputFolderPath = folder;
        }
    }

    [RelayCommand]
    private async Task ResizeAsync()
    {
        if (!CanResize)
        {
            return;
        }

        string[] imageFiles = Images.ToArray();
        int width = Math.Max(1, (int)Width);
        int height = Math.Max(1, (int)Height);
        decimal? scaleFactor = UseCustomSize ? null : ScaleFactor;
        ImageResizeMode mode = GetResizeMode();
        ImageResizeOutputFormat format = GetOutputFormat();
        int quality = (int)Quality;
        Color backgroundColor = ToDrawingColor(BackgroundColor);
        string outputFolderPath = OutputFolderPath;
        string outputFileName = OutputFileName;

        IsBusy = true;
        Message = string.Empty;
        try
        {
            List<string> outputFiles = await Task.Run(() => ResizeImages(imageFiles, width, height,
                scaleFactor, mode, format, quality, backgroundColor, outputFolderPath, outputFileName));
            if (outputFiles.Count > 0)
            {
                FileHelpers.OpenFolderWithFile(outputFiles[0]);
            }
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(ImageResizerViewModel), "Failed to resize images.", ex);
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyToClipboardAsync()
    {
        if (!CanCopyToClipboard)
        {
            return;
        }

        string filePath = SelectedImage ?? Images.FirstOrDefault() ?? string.Empty;
        int width = Math.Max(1, (int)Width);
        int height = Math.Max(1, (int)Height);
        decimal? scaleFactor = UseCustomSize ? null : ScaleFactor;
        ImageResizeMode mode = GetResizeMode();
        ImageResizeOutputFormat format = GetOutputFormat();
        Color backgroundColor = ToDrawingColor(BackgroundColor);
        string fileName = GetClipboardFileName(filePath);

        IsBusy = true;
        Message = string.Empty;
        try
        {
            using SKBitmap? output = await Task.Run(() =>
                ImageResizerService.CreateClipboardImage(filePath, width, height, scaleFactor, mode, format,
                    backgroundColor));

            if (output == null)
            {
                Message = Localization.Strings.ImageResizerWindow_Copy_failed;
                return;
            }

            Message = ClipboardHelpers.CopyImage(output, fileName)
                ? Localization.Strings.ImageResizerWindow_Copied_to_clipboard
                : Localization.Strings.ImageResizerWindow_Copy_failed;
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(ImageResizerViewModel),
                "Failed to copy the resized image to the clipboard.", ex);
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedImageChanged(string? value)
    {
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(PreviewFilePath));
        QueuePreviewRefresh();
    }
    partial void OnWidthChanged(decimal value) => NotifyOptionsChanged();
    partial void OnHeightChanged(decimal value) => NotifyOptionsChanged();
    partial void OnSelectedResizeModeIndexChanged(int value) => NotifyOptionsChanged();
    partial void OnScaleFactorIndexChanged(int value) => ScaleFactor = ScaleFactorValue;
    partial void OnScaleFactorChanged(decimal value) => NotifyOptionsChanged();
    partial void OnSelectedOutputFormatIndexChanged(int value) => NotifyOptionsChanged();
    partial void OnQualityChanged(decimal value) => NotifyOptionsChanged();
    partial void OnBackgroundColorChanged(AvaloniaColor value) => NotifyOptionsChanged();
    partial void OnOutputFolderPathChanged(string value) => NotifyStateChanged();
    partial void OnOutputFileNameChanged(string value) => NotifyStateChanged();
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanResize));
        OnPropertyChanged(nameof(CanCopyToClipboard));
    }

    // Mirrors the file name the saved result would get, so pasted images carry a meaningful name.
    private string GetClipboardFileName(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return string.Empty;
        }

        string extension = GetOutputFormat() == ImageResizeOutputFormat.Jpeg ? "jpg" : "png";
        string fileName = InputFileNameParser.Parse(OutputFileName, filePath);
        return string.IsNullOrWhiteSpace(fileName)
            ? Path.GetFileName(filePath)
            : Path.ChangeExtension(fileName, extension);
    }

    private void NotifyCollectionChanged()
    {
        OnPropertyChanged(nameof(HasImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(PreviewFilePath));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanResize));
        OnPropertyChanged(nameof(CanCopyToClipboard));
        Message = string.Empty;
        QueuePreviewRefresh();
    }

    private void NotifyOptionsChanged()
    {
        OnPropertyChanged(nameof(CanResize));
        OnPropertyChanged(nameof(CanCopyToClipboard));
        OnPropertyChanged(nameof(PreviewSizeText));
        Message = string.Empty;
        QueuePreviewRefresh();
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(CanResize));
        Message = string.Empty;
    }

    private void QueuePreviewRefresh()
    {
        _previewCancellationTokenSource?.Cancel();
        _previewCancellationTokenSource?.Dispose();
        _previewCancellationTokenSource = new CancellationTokenSource();
        _ = RefreshPreviewAsync(_previewCancellationTokenSource.Token);
    }

    private async Task RefreshPreviewAsync(CancellationToken cancellationToken)
    {
        int version = ++_previewVersion;
        string? filePath = SelectedImage ?? Images.FirstOrDefault();
        if (_isDisposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || Width < 1 || Height < 1)
        {
            ReplacePreview(null);
            SetOutputSize(0, 0);
            IsPreviewLoading = false;
            return;
        }

        IsPreviewLoading = true;
        try
        {
            await Task.Delay(100, cancellationToken);
            decimal? scaleFactor = UseCustomSize ? null : ScaleFactor;
            int width = Math.Max(1, (int)Width);
            int height = Math.Max(1, (int)Height);
            ImageResizeMode mode = GetResizeMode();
            ImageResizeOutputFormat format = GetOutputFormat();
            int quality = (int)Quality;
            Color backgroundColor = ToDrawingColor(BackgroundColor);
            (byte[] PreviewBytes, Size Target) result = await Task.Run(() =>
            {
                if (scaleFactor is decimal scale)
                {
                    Size target = ImageResizerService.TryGetImageSize(filePath, out Size sourceSize)
                        ? ImageResizerService.GetScaledSize(sourceSize.Width, sourceSize.Height, scale)
                        : new Size(width, height);
                    byte[] bytes = ImageResizerService.CreatePreviewScaled(filePath, scale,
                        mode, format, quality, backgroundColor);
                    return (bytes, target);
                }

                byte[] preview = ImageResizerService.CreatePreview(filePath, width, height,
                    mode, format, quality, backgroundColor);
                return (preview, new Size(width, height));
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            AvaloniaBitmap? preview = null;
            if (result.PreviewBytes.Length > 0)
            {
                using MemoryStream stream = new(result.PreviewBytes, writable: false);
                preview = new AvaloniaBitmap(stream);
            }

            if (version == _previewVersion && !_isDisposed)
            {
                ReplacePreview(preview);
                SetOutputSize(result.PreviewBytes.Length > 0 ? result.Target.Width : 0,
                    result.PreviewBytes.Length > 0 ? result.Target.Height : 0);
            }
            else
            {
                preview?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _previewVersion && !_isDisposed)
            {
                ReplacePreview(null);
                SetOutputSize(0, 0);
                ToolsDiagnostics.ReportWarning(nameof(ImageResizerViewModel), "Failed to create resize preview.", ex);
            }
        }
        finally
        {
            if (version == _previewVersion && !_isDisposed)
            {
                IsPreviewLoading = false;
            }
        }
    }

    private void ReplacePreview(AvaloniaBitmap? preview)
    {
        PreviewImage?.Dispose();
        PreviewImage = preview;
    }

    private void SetOutputSize(int width, int height)
    {
        if (_outputWidth == width && _outputHeight == height)
        {
            return;
        }

        _outputWidth = width;
        _outputHeight = height;
        OnPropertyChanged(nameof(PreviewSizeText));
    }

    private ImageResizeMode GetResizeMode() =>
        (ImageResizeMode)Math.Clamp(SelectedResizeModeIndex, 0, 2);

    private ImageResizeOutputFormat GetOutputFormat() =>
        (ImageResizeOutputFormat)Math.Clamp(SelectedOutputFormatIndex, 0, 1);

    private static string SaveClipboardImage(SKBitmap image)
    {
        string folder = Path.Combine(Path.GetTempPath(), "ShareX");
        Directory.CreateDirectory(folder);
        string baseName = $"Clipboard {DateTime.Now:yyyy-MM-dd HH-mm-ss}";
        string filePath = Path.Combine(folder, baseName + ".png");
        for (int index = 2; File.Exists(filePath); index++)
        {
            filePath = Path.Combine(folder, $"{baseName} ({index}).png");
        }

        SkiaImageHelpers.Save(image, filePath, SKEncodedImageFormat.Png);
        return filePath;
    }

    private static string GetDefaultOutputFolder()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return Directory.Exists(pictures) ? pictures : Path.GetTempPath();
    }

    private static List<string> ResizeImages(IEnumerable<string> imageFiles, int width, int height,
        decimal? scaleFactor, ImageResizeMode mode, ImageResizeOutputFormat format, int quality, Color backgroundColor,
        string outputFolderPath, string outputFileName)
    {
        List<string> outputFiles = [];
        string extension = format == ImageResizeOutputFormat.Jpeg ? "jpg" : "png";

        foreach (string filePath in imageFiles)
        {
            if (!File.Exists(filePath))
            {
                continue;
            }

            using SKBitmap? source = SkiaImageHelpers.LoadImage(filePath);
            if (source == null)
            {
                continue;
            }

            using SKBitmap output = scaleFactor is decimal scale
                ? ImageResizerService.Resize(source, scale, mode)
                : ImageResizerService.Resize(source, width, height, mode);
            string outputPath = Path.Combine(outputFolderPath,
                InputFileNameParser.Parse(outputFileName, filePath));
            outputPath = Path.ChangeExtension(outputPath, extension);
            ImageResizerService.Save(output, outputPath, format, quality, backgroundColor);
            outputFiles.Add(outputPath);
        }

        return outputFiles;
    }

    private static Color ToDrawingColor(AvaloniaColor color) => Color.FromArgb(color.R, color.G, color.B);

    public void Dispose()
    {
        _isDisposed = true;
        _previewVersion++;
        _previewCancellationTokenSource?.Cancel();
        _previewCancellationTokenSource?.Dispose();
        _previewCancellationTokenSource = null;
        ReplacePreview(null);
    }
}
