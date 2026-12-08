using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RedSnapper;

public partial class EditorWindow : Window
{
    private static readonly (string Name, Color Color)[] Palette =
    [
        ("Red", Colors.Red), ("Orange", Colors.DarkOrange), ("Yellow", Colors.Gold),
        ("Green", Colors.LimeGreen), ("Blue", Colors.DodgerBlue), ("Purple", Colors.MediumPurple),
        ("Black", Colors.Black), ("White", Colors.White),
    ];

    private readonly Stack<List<Annotation>> undo = new();
    private readonly Stack<List<Annotation>> redo = new();
    private string? path;
    private HistoryEntry? entry;
    private bool dirty;
    private double zoom = 1;

    private sealed class StripItem
    {
        public StripItem(HistoryEntry entry)
        {
            Entry = entry;
            Revision = entry.Revision;
            Edited = entry.Edited;
            When = entry.Created.ToString("ddd MMM d, h:mm tt");
            var thumb = new BitmapImage();
            thumb.BeginInit();
            thumb.UriSource = new Uri(HistoryService.DisplayPathOf(entry));
            thumb.DecodePixelWidth = 260;
            thumb.CacheOption = BitmapCacheOption.OnLoad;
            thumb.EndInit();
            thumb.Freeze();
            Thumbnail = thumb;
        }

        public HistoryEntry Entry { get; }
        public int Revision { get; }
        public bool Edited { get; }
        public string When { get; }
        public BitmapSource Thumbnail { get; }
    }

    private const int FilmstripSize = 20;
    private readonly Dictionary<Guid, StripItem> stripCache = new();
    private bool updatingStrip;

    public EditorWindow(BitmapSource image, string? path = null, HistoryEntry? entry = null)
    {
        InitializeComponent();
        this.path = path;
        this.entry = entry;

        View.Image = image;
        if (entry != null) View.ReplaceAnnotations(HistoryService.LoadAnnotations(entry));
        View.Changing += PushUndo;
        View.Changed += UpdateStatus;
        View.PromptText = Prompt;
        // Clicking the screenshot takes focus away from the filmstrip, so Delete removes annotations again.
        View.Focusable = true;
        View.FocusVisualStyle = null;
        View.PreviewMouseDown += (_, _) => View.Focus();
        Closing += (_, _) => SaveToHistory();
        HistoryService.Changed += OnHistoryChanged;
        Closed += (_, _) => HistoryService.Changed -= OnHistoryChanged;
        RefreshFilmstrip();

        foreach (var (name, color) in Palette)
        {
            var swatch = new RadioButton
            {
                Tag = color,
                ToolTip = name,
                GroupName = "colors",
                Background = new SolidColorBrush(color),
                Style = (Style)FindResource("Swatch"),
            };
            swatch.Click += Swatch_Click;
            ColorPanel.Children.Add(swatch);
        }
        ((RadioButton)ColorPanel.Children[0]).IsChecked = true;

        Title = path == null ? "Red Snapper Editor" : $"Red Snapper Editor - {System.IO.Path.GetFileName(path)}";
        UseLayoutRounding = true; // keeps the image on whole device pixels so 100% view isn't smeared by a fractional offset
        Loaded += (_, _) => FitZoom();
        UpdateOptions();
        PreviewKeyDown += Window_PreviewKeyDown;
        UpdateStatus();
    }

    private void FitZoom()
    {
        var img = View.CropArea;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double fit = Math.Min(
            Math.Max(100, Scroller.ActualWidth - 40) / img.Width,
            Math.Max(100, Scroller.ActualHeight - 40) / img.Height);
        SetZoom(Math.Min(1 / dpi, fit));
    }

    private void SetZoom(double value)
    {
        zoom = Math.Clamp(value, 0.1, 8);
        ZoomHost.LayoutTransform = new ScaleTransform(zoom, zoom);
        // Shrinking needs a good filter; at 1:1 or larger, keep pixels crisp instead of smeared.
        double devicePerPixel = zoom * VisualTreeHelper.GetDpi(this).DpiScaleX;
        RenderOptions.SetBitmapScalingMode(View, devicePerPixel < 0.999 ? BitmapScalingMode.Fant : BitmapScalingMode.NearestNeighbor);
        UpdateStatus();
    }

    private void Scroller_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        SetZoom(zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1));
        e.Handled = true;
    }

    private void UpdateStatus()
    {
        if (StatusText == null) return;
        var area = View.CropArea;
        ResetCropButton.Visibility = View.IsCropped ? Visibility.Visible : Visibility.Collapsed;
        int count = View.Annotations.Count(a => a is not CropAnnotation);
        StatusText.Text = $"{(int)Math.Round(area.Width)} × {(int)Math.Round(area.Height)}px  |  {count} annotations  |  Ctrl+wheel zooms";
        ZoomText.Text = zoom.ToString("P0");
    }

    private List<Annotation> Snapshot() => View.Annotations.Select(a => a.Clone()).ToList();

    private void PushUndo()
    {
        dirty = true;
        undo.Push(Snapshot());
        redo.Clear();
    }

    // Annotations are kept with the capture in History; the original image is never modified.
    private void SaveToHistory()
    {
        if (entry == null || !dirty || !HistoryService.Contains(entry)) return;
        if (HistoryService.SaveEdit(entry, View.Annotations, View.RenderToBitmap())) dirty = false;
    }

    // Switches this window to another capture, keeping the current one's edits.
    public void ShowEntry(BitmapSource image, HistoryEntry newEntry)
    {
        if (entry?.Id == newEntry.Id) { SelectInFilmstrip(); return; }
        SaveToHistory();
        undo.Clear();
        redo.Clear();
        dirty = false;
        entry = newEntry;
        path = null;
        Title = "Red Snapper Editor";
        View.Image = image;
        View.ReplaceAnnotations(HistoryService.LoadAnnotations(newEntry));
        Dispatcher.BeginInvoke(new Action(FitZoom), System.Windows.Threading.DispatcherPriority.Loaded);
        RefreshFilmstrip();
    }

    private void OnHistoryChanged() => Dispatcher.BeginInvoke(new Action(RefreshFilmstrip));

    private void RefreshFilmstrip()
    {
        FilmstripBar.Visibility = entry == null ? Visibility.Collapsed : Visibility.Visible;
        if (entry == null) return;
        bool hadFocus = Filmstrip.IsKeyboardFocusWithin;

        var recent = HistoryService.Recent(FilmstripSize).ToList();
        // The open capture always stays visible, even if it has scrolled out of the recent list.
        if (HistoryService.Contains(entry) && recent.All(e => e.Id != entry.Id)) recent.Add(entry);

        var items = new List<StripItem>();
        foreach (var e in recent)
        {
            if (!stripCache.TryGetValue(e.Id, out var item) || item.Revision != e.Revision || item.Edited != e.Edited)
            {
                try { item = new StripItem(e); }
                catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException) { continue; }
                stripCache[e.Id] = item;
            }
            items.Add(item);
        }
        foreach (var stale in stripCache.Keys.Where(k => items.All(i => i.Entry.Id != k)).ToList()) stripCache.Remove(stale);

        // Keep a multi-selection across rebuilds; fall back to the open capture.
        var keep = Filmstrip.SelectedItems.OfType<StripItem>().Select(i => i.Entry.Id).ToHashSet();
        updatingStrip = true;
        Filmstrip.ItemsSource = items;
        foreach (var i in items.Where(i => keep.Contains(i.Entry.Id))) Filmstrip.SelectedItems.Add(i);
        updatingStrip = false;
        if (Filmstrip.SelectedItems.Count == 0) SelectInFilmstrip();
        // Rebuilding the list drops keyboard focus; give it back so Delete keeps working on the strip.
        if (hadFocus) Dispatcher.BeginInvoke(new Action(FocusSelectedThumbnail), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void SelectInFilmstrip()
    {
        if (entry == null) return;
        var item = Filmstrip.Items.OfType<StripItem>().FirstOrDefault(i => i.Entry.Id == entry.Id);
        updatingStrip = true;
        Filmstrip.SelectedItem = item;
        updatingStrip = false;
        if (item != null) Filmstrip.ScrollIntoView(item);
    }

    private void Filmstrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingStrip || e.AddedItems.OfType<StripItem>().LastOrDefault() is not { } item || item.Entry.Id == entry?.Id) return;
        try
        {
            ShowEntry(HistoryService.LoadOriginal(item.Entry), item.Entry);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        {
            MessageBox.Show(this, $"Could not open this capture:\n{ex.Message}", "Red Snapper");
            SelectInFilmstrip();
        }
    }

    private void Undo()
    {
        if (undo.Count == 0) return;
        redo.Push(Snapshot());
        View.ReplaceAnnotations(undo.Pop());
    }

    private void Redo()
    {
        if (redo.Count == 0) return;
        undo.Push(Snapshot());
        View.ReplaceAnnotations(redo.Pop());
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == Key.Delete && entry != null && Filmstrip.IsKeyboardFocusWithin) { DeleteCurrentCapture(); e.Handled = true; }
        else if (e.Key is Key.Delete or Key.Back) { View.DeleteSelected(); e.Handled = true; }
        else if (ctrl && e.Key == Key.Z) { Undo(); e.Handled = true; }
        else if (ctrl && e.Key == Key.Y) { Redo(); e.Handled = true; }
        else if (ctrl && e.Key == Key.S) { Save(); e.Handled = true; }
        else if (ctrl && e.Key == Key.C) { CopyToClipboard(); e.Handled = true; }
        else if (e.Key == Key.Escape && View.Selected != null) { View.Selected = null; View.InvalidateVisual(); e.Handled = true; }
    }

    private void DeleteCurrentCapture()
    {
        if (entry == null) return;
        var items = Filmstrip.Items.OfType<StripItem>().ToList();
        var doomed = Filmstrip.SelectedItems.OfType<StripItem>().Select(i => i.Entry).ToList();
        if (doomed.Count == 0) doomed.Add(entry);
        string what = doomed.Count == 1 ? "this capture" : $"these {doomed.Count} captures";
        if (MessageBox.Show(this, $"Delete {what} from History? This can't be undone.", "Red Snapper",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        var ids = doomed.Select(d => d.Id).ToHashSet();
        bool currentGone = ids.Contains(entry.Id);
        StripItem? next = null;
        if (currentGone)
        {
            // Prefer the next older surviving capture, otherwise the newer one.
            int index = items.FindIndex(i => i.Entry.Id == entry.Id);
            next = items.Skip(index + 1).FirstOrDefault(i => !ids.Contains(i.Entry.Id))
                   ?? items.Take(Math.Max(index, 0)).LastOrDefault(i => !ids.Contains(i.Entry.Id));
            dirty = false;
        }
        foreach (var d in doomed) HistoryService.Delete(d);
        if (!currentGone) { RefreshFilmstrip(); return; }
        if (next == null) { Close(); return; }

        try
        {
            ShowEntry(HistoryService.LoadOriginal(next.Entry), next.Entry);
            Dispatcher.BeginInvoke(new Action(FocusSelectedThumbnail), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        {
            MessageBox.Show(this, $"Could not open the next capture:\n{ex.Message}", "Red Snapper");
        }
    }

    private void FocusSelectedThumbnail()
    {
        if (Filmstrip.SelectedItem != null)
            (Filmstrip.ItemContainerGenerator.ContainerFromItem(Filmstrip.SelectedItem) as ListBoxItem)?.Focus();
    }

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        var el = (FrameworkElement)sender;
        View.Tool = Enum.Parse<Tool>((string)el.Tag);
        View.Selected = null;
        View.InvalidateVisual();
        ToolLabel.Text = el.ToolTip as string ?? "";
        UpdateOptions();
    }

    private void UpdateOptions()
    {
        var t = View.Tool;
        bool select = t == Tool.Select;
        bool noColor = t is Tool.Pixelate or Tool.Blur or Tool.Solid or Tool.Fill or Tool.Crop;
        ColorGroup.Visibility = noColor ? Visibility.Collapsed : Visibility.Visible;
        WidthGroup.Visibility = noColor || t == Tool.Highlight ? Visibility.Collapsed : Visibility.Visible;
        HeadGroup.Visibility = select || t == Tool.Arrow ? Visibility.Visible : Visibility.Collapsed;
        DashedBox.Visibility = select || t is Tool.Arrow or Tool.Line or Tool.Rectangle or Tool.Ellipse ? Visibility.Visible : Visibility.Collapsed;
        FilledBox.Visibility = select || t is Tool.Rectangle or Tool.Ellipse ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(zoom * 1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(zoom / 1.25);
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => FitZoom();
    private void Zoom100_Click(object sender, RoutedEventArgs e) => SetZoom(1 / VisualTreeHelper.GetDpi(this).DpiScaleX);

    private void Style_Changed(object sender, RoutedEventArgs e)
    {
        if (View == null || FilledBox == null || DashedBox == null) return;
        if (HeadBox.SelectedItem is ComboBoxItem item)
            View.Head = Enum.Parse<ArrowHead>((string)item.Tag);
        View.Dashed = DashedBox.IsChecked == true;
        View.Filled = FilledBox.IsChecked == true;
        View.ApplyStyleToSelected();
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e) => View.ResetCrop();

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        var color = (Color)((FrameworkElement)sender).Tag;
        View.StrokeColor = color;
        View.RecolorSelected(color);
    }

    private void Width_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (View == null) return;
        View.Thickness = e.NewValue;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();
    private void Delete_Click(object sender, RoutedEventArgs e) => View.DeleteSelected();
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyToClipboard();

    private async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Recognizing text…";
        try
        {
            var text = await OcrService.RecognizeAsync(View.Image!);
            if (text == null)
            {
                MessageBox.Show(this, "No text recognition language is installed. Add a language in Windows Settings > Time & language.", "Red Snapper");
                UpdateStatus();
            }
            else if (string.IsNullOrWhiteSpace(text))
            {
                StatusText.Text = "No text found";
            }
            else
            {
                Clipboard.SetText(text);
                StatusText.Text = $"Copied {text.Length} characters of text to clipboard";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, ex.Message, "Red Snapper");
            UpdateStatus();
        }
    }
    private void Save_Click(object sender, RoutedEventArgs e) => Save();
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAs();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All files|*.*" };
        if (dlg.ShowDialog(this) == true) App.OpenImageFile(dlg.FileName);
    }

    private void CopyToClipboard()
    {
        try
        {
            Clipboard.SetImage(View.RenderToBitmap());
            SaveToHistory();
            StatusText.Text = "Copied to clipboard";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            MessageBox.Show(this, "The clipboard is busy. Try again.", "Red Snapper");
        }
    }

    private void Save()
    {
        if (path == null)
        {
            var dir = LibraryFolder();
            Directory.CreateDirectory(dir);
            path = System.IO.Path.Combine(dir, $"Red Snapper {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        }
        WriteImage(path);
    }

    private void SaveAs()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "PNG|*.png|JPEG|*.jpg|Bitmap|*.bmp",
            InitialDirectory = Directory.CreateDirectory(LibraryFolder()).FullName,
            FileName = $"Red Snapper {DateTime.Now:yyyy-MM-dd HH.mm.ss}",
        };
        if (dlg.ShowDialog(this) != true) return;
        path = dlg.FileName;
        WriteImage(path);
    }

    private void WriteImage(string target)
    {
        try
        {
            BitmapEncoder encoder = System.IO.Path.GetExtension(target).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
                ".bmp" => new BmpBitmapEncoder(),
                _ => new PngBitmapEncoder(),
            };
            encoder.Frames.Add(BitmapFrame.Create(View.RenderToBitmap()));
            using var stream = File.Create(target);
            encoder.Save(stream);
            Title = $"Red Snapper Editor - {System.IO.Path.GetFileName(target)}";
            StatusText.Text = $"Saved to {target}";
            SaveToHistory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Could not save");
        }
    }

    private static string LibraryFolder() => AppSettings.Current.EffectiveSaveFolder;

    private string? Prompt(string title)
    {
        var box = new TextBox { MinWidth = 300, Margin = new Thickness(12, 12, 12, 6) };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 70, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 70 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 6, 12, 12) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(buttons);

        var dialog = new Window
        {
            Title = title, Owner = this, Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true && box.Text.Length > 0 ? box.Text : null;
    }
}
