using Avalonia.Controls;
using Avalonia.Input;

namespace VESPER;

internal sealed class DownloadQueue : ListBox
{
    protected override System.Type StyleKeyOverride => typeof(ListBox);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new DownloadRow();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Navigation and checked downloads are independent, as in the Windows queue.
    }

    private sealed class DownloadRow : ListBoxItem
    {
        protected override System.Type StyleKeyOverride => typeof(ListBoxItem);

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                Focus(NavigationMethod.Pointer);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
        }
    }
}
