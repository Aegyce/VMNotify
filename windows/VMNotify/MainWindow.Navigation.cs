using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Input;
using Panel = System.Windows.Controls.Panel;

namespace VMNotify;

public partial class MainWindow
{
    private void NavChecked(object sender, RoutedEventArgs e)
    {
        if (sender != pages[currentPage].Tab)
            SelectPage(Array.FindIndex(pages, p => p.Tab == sender));
    }
    private void ConnectionClicked(object sender, RoutedEventArgs e) => SelectPage(1);
    private void AppsClicked(object sender, RoutedEventArgs e) => SelectPage(2);

    private const double NavigationSpeed = 2;
    private static TimeSpan NavigationTime(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds / NavigationSpeed);
    private Storyboard? transition;

    private void SelectPage(int index) =>
        SwitchPage(index, IsLoaded && IsVisible && !previewMode && SystemParameters.ClientAreaAnimation);

    private void SwitchPage(int index, bool animate)
    {
        if (currentPage == index) return;
        var previous = pages[currentPage].View;
        var next = pages[index];
        HideScrollbarImmediately();
        overlayBar = null;
        currentPage = index;
        next.Tab.IsChecked = true;
        if (previous.IsKeyboardFocusWithin) next.Tab.Focus();
        previous.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(previous, KeyboardNavigationMode.None);
        next.View.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(next.View, KeyboardNavigationMode.Continue);
        suppressScrollUntil = DateTime.UtcNow + NavigationTime(120);
        bool entering = next.View.Visibility != Visibility.Visible;
        if (entering) {
            // Keep the old viewport, title and footer intact above the incoming page.
            Panel.SetZIndex(next.View, pages.Where(p => p.View.Visibility == Visibility.Visible)
                .Min(p => Panel.GetZIndex(p.View)) - 1);
            next.View.Visibility = Visibility.Visible;
            if (next.Scroll?.VerticalOffset > 0) next.Scroll.ScrollToTop();
        }

        PositionIndicator(animate);
        if (!animate) { FinishTransition(); return; }

        // Keep cleanup and preparation of the next form off the last moving frames.
        var motion = new Storyboard { Duration = NavigationTime(285) };
        foreach (var (view, _, _) in pages) {
            if (view.Visibility != Visibility.Visible) continue;
            // Reversing mid-fade starts at the displayed alpha. Opaque layers below
            // the destination stay in place until it covers them completely.
            double target = Panel.GetZIndex(view) > Panel.GetZIndex(next.View) ? 0 : 1;
            if (target == 1 && view.Opacity == 1) continue;
            var fade = new DoubleAnimation(view.Opacity, target, NavigationTime(205)) {
                AccelerationRatio = .28, DecelerationRatio = .44
            };
            Storyboard.SetTarget(fade, view);
            Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
            motion.Children.Add(fade);
        }
        bool interrupted = transition != null;
        transition?.Remove(this);
        transition = motion;
        motion.Completed += (_, _) => { if (transition == motion) FinishTransition(); };
        motion.Begin(this, HandoffBehavior.SnapshotAndReplace, true);
        if (interrupted) motion.SeekAlignedToLastTick(this, TimeSpan.Zero, TimeSeekOrigin.BeginTime);
        if (entering) AnimateContent(previous, next.View);
    }

    private void FinishTransition()
    {
        foreach (var (view, _, _) in pages) {
            if (view != pages[currentPage].View && view.Visibility == Visibility.Visible)
                view.Visibility = Visibility.Hidden;
        }
        if (pages[currentPage].View != RulesView && preparedRule == null) RulesHost.Content = null;
        Panel.SetZIndex(pages[currentPage].View, 0);
        transition?.Remove(this);
        transition = null;
        if (IsVisible && pages[currentPage].View == AppsView && RulesHost.Content == null && !previewMode)
            Dispatcher.InvokeAsync(PrepareRule, DispatcherPriority.ApplicationIdle);
    }

    private void AnimateContent(FrameworkElement previous, FrameworkElement page)
    {
        // Start gently under the outgoing layer and keep moving after it clears.
        void Slide(FrameworkElement section, double distance, int duration, bool horizontal = false)
        {
            if (section.RenderTransform is not TranslateTransform) section.RenderTransform = new TranslateTransform();
            var axis = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            section.RenderTransform.BeginAnimation(axis, new DoubleAnimation(distance, 0, NavigationTime(duration)) {
                AccelerationRatio = .24, DecelerationRatio = .72, FillBehavior = FillBehavior.Stop
            });
        }

        if (page == OverviewView) {
            Slide(StatusCard, 6, 235);
            Slide(OverviewLinks, 9, 260);
            Slide(RecentAlerts, 11, 280);
        } else if (page == ConnectionView) {
            Slide(ConnectionDetails, 9, 245, true);
            Slide(ConnectionOptions, 12, 275, true);
        } else if (page == SettingsView) {
            Slide(StartupOptions, 5, 235);
            Slide(ScheduleCard, 10, 270);
            Slide(CalendarCard, 8, 285);
        } else if (page == RulesView) {
            Slide(RulesHost, 20, 275, true);
        } else if (page == AppsView && previous == RulesView) {
            Slide(AppsScroll, -16, 265, true);
        } else if (page == AppsView) {
            if (AppItems.HasItems) Slide(AppItems, 11, 275);
            else Slide(EmptyApps, 6, 245);
        } else if (page == AboutView) {
            UpdateDetails.BeginAnimation(OpacityProperty, new DoubleAnimation(.7, 1, NavigationTime(275)) {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void PositionIndicator(bool animate)
    {
        var tab = pages[currentPage].Tab;
        var y = tab.TranslatePoint(new System.Windows.Point(0, (tab.ActualHeight - NavIndicator.Height) / 2), Sidebar).Y;
        var from = IndicatorOffset.Y;
        IndicatorOffset.Y = y;
        // The About tab sits apart from the others. Avoid sweeping across the empty space.
        if (Math.Abs(y - from) > 150) from = y + Math.CopySign(12, from - y);
        IndicatorOffset.BeginAnimation(TranslateTransform.YProperty, animate && from != y ?
            new DoubleAnimation(from, y, NavigationTime(165)) {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            } : null);
    }

    private async void PreparePages(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) { FinishTransition(); return; }
        // Hidden pages participate in layout, so the first click doesn't have
        // to construct controls, lay out the list or measure a new footer.
        foreach (var (view, _, _) in pages) {
            if (view == RulesView || view.Visibility != Visibility.Collapsed) continue;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!IsVisible || quitting) return;
            if (view.Visibility == Visibility.Collapsed) view.Visibility = Visibility.Hidden;
        }
        if (transition == null && AppItems.HasItems) {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            PrepareRule();
        }
    }
}
