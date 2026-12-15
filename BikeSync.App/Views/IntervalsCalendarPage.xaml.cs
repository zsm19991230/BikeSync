using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BikeSync.App.ViewModels;

namespace BikeSync.App.Views;

public partial class IntervalsCalendarPage : UserControl
{
    private DateTimeOffset _lastMonthWheel = DateTimeOffset.MinValue;
    private IntervalsCalendarViewModel? _viewModel;

    public IntervalsCalendarPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as IntervalsCalendarViewModel);
        ScrollToTop();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(null);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(DataContext as IntervalsCalendarViewModel);
        ScrollToTop();
    }

    private void AttachViewModel(IntervalsCalendarViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.CalendarBuilt -= OnCalendarBuilt;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.CalendarBuilt += OnCalendarBuilt;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnCalendarBuilt(object? sender, EventArgs e)
    {
        ScrollToTop();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IntervalsCalendarViewModel.SelectedEvent) ||
            _viewModel?.SelectedEvent is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() => DetailsPanel.BringIntoView()),
            DispatcherPriority.ContextIdle);
    }

    private void ScrollToTop()
    {
        Dispatcher.BeginInvoke(
            new Action(() => PageScroller.ScrollToTop()),
            DispatcherPriority.ContextIdle);
    }

    private void OnMonthBoardPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastMonthWheel < TimeSpan.FromMilliseconds(300))
        {
            e.Handled = true;
            return;
        }

        _lastMonthWheel = now;
        if (e.Delta > 0)
        {
            _viewModel.PreviousMonthCommand.Execute(null);
        }
        else if (e.Delta < 0)
        {
            _viewModel.NextMonthCommand.Execute(null);
        }

        e.Handled = true;
    }
}
