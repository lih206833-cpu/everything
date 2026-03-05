using FastSearch.App.Wpf.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FastSearch.App.Wpf;

public partial class MainWindow : Window
{
    private const double LoadMoreViewportRatio = 0.70;
    private const double MinLoadMoreThresholdPixels = 180;
    private static readonly TimeSpan LoadMoreDebounceWindow = TimeSpan.FromMilliseconds(140);

    private readonly MainViewModel _viewModel;
    private bool _loadMoreRequestInFlight;
    private DateTimeOffset _lastLoadMoreRequestAt = DateTimeOffset.MinValue;
    private ScrollViewer? _resultsScrollViewer;
    private bool _isHorizontalDragActive;
    private Point _horizontalDragStartPoint;
    private double _horizontalDragStartOffset;
    private Cursor? _cursorBeforeHorizontalDrag;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
        EnsureResultsScrollViewer();
        SearchTextBox.Focus();
        Keyboard.Focus(SearchTextBox);
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        await _viewModel.DisposeAsync();
    }

    private void ResultsGrid_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.OpenSelectedFileCommand.CanExecute(null))
        {
            _viewModel.OpenSelectedFileCommand.Execute(null);
        }
    }

    private async void ResultsGrid_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_loadMoreRequestInFlight)
        {
            return;
        }

        if (e.ExtentHeightChange <= 0 && e.VerticalChange <= 0)
        {
            return;
        }

        if (!IsNearBottom(e.ExtentHeight, e.ViewportHeight, e.VerticalOffset))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastLoadMoreRequestAt < LoadMoreDebounceWindow)
        {
            return;
        }

        _lastLoadMoreRequestAt = now;
        _loadMoreRequestInFlight = true;
        try
        {
            await LoadMoreWithCompensationAsync();
        }
        finally
        {
            _loadMoreRequestInFlight = false;
        }
    }

    private async Task LoadMoreWithCompensationAsync()
    {
        var before = _viewModel.ResultCount;
        await _viewModel.LoadNextPageIfNeededAsync();

        EnsureResultsScrollViewer();
        if (_resultsScrollViewer is null || !IsNearBottom(_resultsScrollViewer))
        {
            return;
        }

        var afterFirstLoad = _viewModel.ResultCount;
        if (afterFirstLoad <= before)
        {
            return;
        }

        await _viewModel.LoadNextPageIfNeededAsync();
    }

    private void ResultsGrid_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            return;
        }

        EnsureResultsScrollViewer();
        if (_resultsScrollViewer is null || _resultsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        var targetOffset = _resultsScrollViewer.HorizontalOffset - e.Delta;
        _resultsScrollViewer.ScrollToHorizontalOffset(ClampHorizontalOffset(targetOffset));
        e.Handled = true;
    }

    private void ResultsGrid_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        EnsureResultsScrollViewer();
        if (_resultsScrollViewer is null || _resultsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        _isHorizontalDragActive = true;
        _horizontalDragStartPoint = e.GetPosition(ResultsGrid);
        _horizontalDragStartOffset = _resultsScrollViewer.HorizontalOffset;
        _cursorBeforeHorizontalDrag = Cursor;
        Cursor = Cursors.SizeWE;
        Mouse.Capture(ResultsGrid, CaptureMode.SubTree);
        e.Handled = true;
    }

    private void ResultsGrid_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isHorizontalDragActive || _resultsScrollViewer is null)
        {
            return;
        }

        var current = e.GetPosition(ResultsGrid);
        var deltaX = current.X - _horizontalDragStartPoint.X;
        var targetOffset = _horizontalDragStartOffset - deltaX;
        _resultsScrollViewer.ScrollToHorizontalOffset(ClampHorizontalOffset(targetOffset));
        e.Handled = true;
    }

    private void ResultsGrid_OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        StopHorizontalDrag();
        e.Handled = true;
    }

    private void ResultsGrid_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        StopHorizontalDrag();
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        {
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            if (_viewModel.OpenContainingFolderCommand.CanExecute(null))
            {
                _viewModel.OpenContainingFolderCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void EnsureResultsScrollViewer()
    {
        _resultsScrollViewer ??= FindVisualChild<ScrollViewer>(ResultsGrid);
    }

    private void StopHorizontalDrag()
    {
        if (!_isHorizontalDragActive)
        {
            return;
        }

        _isHorizontalDragActive = false;
        Cursor = _cursorBeforeHorizontalDrag;
        _cursorBeforeHorizontalDrag = null;

        if (Mouse.Captured == ResultsGrid)
        {
            Mouse.Capture(null);
        }
    }

    private double ClampHorizontalOffset(double offset)
    {
        EnsureResultsScrollViewer();
        if (_resultsScrollViewer is null)
        {
            return 0;
        }

        if (offset < 0)
        {
            return 0;
        }

        if (offset > _resultsScrollViewer.ScrollableWidth)
        {
            return _resultsScrollViewer.ScrollableWidth;
        }

        return offset;
    }

    private bool IsNearBottom(ScrollViewer scrollViewer)
    {
        return IsNearBottom(scrollViewer.ExtentHeight, scrollViewer.ViewportHeight, scrollViewer.VerticalOffset);
    }

    private static bool IsNearBottom(double extentHeight, double viewportHeight, double verticalOffset)
    {
        if (extentHeight <= viewportHeight)
        {
            return false;
        }

        var distanceToBottom = extentHeight - (verticalOffset + viewportHeight);
        var dynamicThreshold = Math.Max(MinLoadMoreThresholdPixels, viewportHeight * LoadMoreViewportRatio);
        return distanceToBottom <= dynamicThreshold;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild)
            {
                return typedChild;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
