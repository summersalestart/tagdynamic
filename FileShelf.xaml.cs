using System.IO;
using System.Windows;
using System.Windows.Input;
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using DataFormats = System.Windows.DataFormats;

namespace DynIsland;

public partial class FileShelf : Window
{
    private System.Windows.Point? origin;
    public FileShelf()
    {
        InitializeComponent();
        DragOver += ShelfDragOver;
        UpdateCount();
    }

    public void AddFiles(string[] paths)
    {
        var known = Files.Items.Cast<FileInfo>().Select(f => f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
            if (File.Exists(path) && known.Add(path)) Files.Items.Add(new FileInfo(path));
        UpdateCount();
    }

    private void UpdateCount() => Status.Text = $"{Files.Items.Count} files";
    private void Clear_Click(object sender, RoutedEventArgs e) { Files.Items.Clear(); UpdateCount(); }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Files.SelectedItems.Cast<FileInfo>().ToArray()) Files.Items.Remove(item);
        UpdateCount();
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        origin = System.Windows.Controls.ItemsControl.ContainerFromElement(Files, e.OriginalSource as DependencyObject)
            is System.Windows.Controls.ListBoxItem ? e.GetPosition(Files) : null;
    }

    private void DragFiles(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (origin is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = start - e.GetPosition(Files);
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        origin = null;
        var files = Files.SelectedItems.Cast<FileInfo>().Select(f => f.FullName).Where(File.Exists).ToArray();
        if (files.Length == 0) { Status.Text = "File unavailable"; return; }
        DragDrop.DoDragDrop(Files, new System.Windows.DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy);
    }

    internal static void ShelfDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ShelfDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddFiles(files);
        ShelfDragOver(sender, e);
    }
}
