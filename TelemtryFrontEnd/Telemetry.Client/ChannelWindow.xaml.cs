using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Telemetry.Contracts;

namespace Telemetry.Client;

public record ChannelRow(string Signal, string Label, bool Added);

public partial class ChannelWindow : Window
{
    private readonly List<string> added;
    private List<SignalInfo> signals = [];
    private Point dragStart;
    private ChannelRow? dragRow;

    public event Action? Changed;

    public ChannelWindow(List<string> added)
    {
        InitializeComponent();
        this.added = added;
    }

    public void Refresh(List<SignalInfo> list)
    {
        signals = list;
        Rebuild();
    }

    private void Rebuild()
    {
        var search = SearchBox.Text.Trim();
        var rows = signals
            .Select(s => new ChannelRow(s.Signal, $"{s.Signal} ({s.Unit})", added.Contains(s.Signal)))
            .ToList();

        AddedList.ItemsSource = added
            .Select(name => rows.FirstOrDefault(r => r.Signal == name))
            .OfType<ChannelRow>()
            .ToList();
        AllList.ItemsSource = rows
            .Where(r => search.Length == 0 || r.Label.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Rebuild();

    private void Channel_Click(object sender, RoutedEventArgs e)
    {
        var row = (ChannelRow)((CheckBox)sender).DataContext;
        if (!added.Remove(row.Signal))
            added.Add(row.Signal);

        Rebuild();
        Changed?.Invoke();
    }

    private void AddedList_MouseDown(object sender, MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(AddedList);
        dragRow = (e.OriginalSource as FrameworkElement)?.DataContext as ChannelRow;
    }

    private void AddedList_MouseMove(object sender, MouseEventArgs e)
    {
        if (dragRow is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        var moved = e.GetPosition(AddedList) - dragStart;
        if (Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var row = dragRow;
        dragRow = null;
        DragDrop.DoDragDrop(AddedList, row, DragDropEffects.Move);
    }

    private void AddedList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ChannelRow)) is not ChannelRow row)
            return;

        var target = (e.OriginalSource as FrameworkElement)?.DataContext as ChannelRow;
        var index = target is null ? added.Count - 1 : added.IndexOf(target.Signal);
        added.Remove(row.Signal);
        added.Insert(Math.Clamp(index, 0, added.Count), row.Signal);

        Rebuild();
        Changed?.Invoke();
    }
}
