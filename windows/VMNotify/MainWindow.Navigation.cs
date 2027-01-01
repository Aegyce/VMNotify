using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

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

    private void SelectPage(int index)
    {
        if (currentPage == index) return;
        var previous = pages[currentPage];
        var next = pages[index];
        currentPage = index;
        previous.Body.Visibility = Visibility.Collapsed;
        if (previous.Footer != null) previous.Footer.Visibility = Visibility.Collapsed;
        if (previous.Body == RulesHost) RulesHost.Content = null;
        PageScroll.Visibility = next.Body == RulesHost ? Visibility.Collapsed : Visibility.Visible;
        suppressScrollUntil = DateTime.UtcNow.AddMilliseconds(120);
        if (PageScroll.VerticalOffset > 0) PageScroll.ScrollToTop();
        HideScrollbarImmediately();
        next.Body.Visibility = Visibility.Visible;
        if (next.Footer != null) next.Footer.Visibility = Visibility.Visible;
        PageTitle.Text = next.Body == RulesHost ? "应用管理 / 通知规则" : (string)next.Tab.Content;
        next.Tab.IsChecked = true;

        bool animate = IsLoaded && IsVisible && !previewMode && SystemParameters.ClientAreaAnimation;
        PositionIndicator(animate);
        AnimatePage(previous.Body, next.Body, animate);
    }

    private Storyboard? transition;

    private void AnimatePage(FrameworkElement previous, FrameworkElement page, bool animate)
    {
        transition?.Remove(this);
        transition = null;
        if (!animate) return;

        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        void Add(FrameworkElement target, PropertyPath path, double start, double end, int duration, int delay)
        {
            // Hold the initial value during the stagger, including the very first frame.
            var frames = new DoubleAnimationUsingKeyFrames();
            frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.Zero));
            if (delay > 0) frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.FromMilliseconds(delay)));
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(end, TimeSpan.FromMilliseconds(delay + duration),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            Storyboard.SetTarget(frames, target);
            Storyboard.SetTargetProperty(frames, path);
            motion.Children.Add(frames);
        }

        void Reveal(FrameworkElement section, double opacity, int duration, double y = 0, int delay = 0, double x = 0)
        {
            Add(section, new PropertyPath(OpacityProperty), opacity, 1, duration, delay);
            if (x == 0 && y == 0) return;
            if (section.RenderTransform is not TranslateTransform) section.RenderTransform = new TranslateTransform();
            var axis = x == 0 ? TranslateTransform.YProperty : TranslateTransform.XProperty;
            Add(section, new PropertyPath("(0).(1)", RenderTransformProperty, axis), x == 0 ? y : x, 0, duration, delay);
        }

        Reveal(PageTitle, .72, 110);
        if (page == OverviewPage) {
            Reveal(StatusCard, .68, 145, y: 5);
            Reveal(OverviewLinks, .58, 165, y: 8, delay: 16);
            Reveal(RecentAlerts, .55, 170, y: 9, delay: 32);
        } else if (page == ConnectionPage) {
            Reveal(ConnectionDetails, .65, 155, x: 7);
            Reveal(ConnectionOptions, .55, 165, x: 10, delay: 20);
            Reveal(ConnectionFooter, .72, 125, delay: 32);
        } else if (page == SettingsPage) {
            Reveal(StartupOptions, .72, 140, y: 4);
            Reveal(ScheduleCard, .58, 175, y: 9, delay: 22);
            Reveal(CalendarCard, .7, 165, y: 6, delay: 36);
        } else if (page == RulesHost) {
            Reveal(RulesHost, .58, 190, x: 14);
        } else if (page == AppsPage && previous == RulesHost) {
            Reveal(PageScroll, .65, 165, x: -10);
        } else if (page == AppsPage) {
            Reveal(AppTools, .62, 125);
            // Move the list as one unit, regardless of the number of applications.
            if (AppItems.HasItems) Reveal(AppItems, .5, 175, y: 10, delay: 22);
            else Reveal(EmptyApps, .54, 150, y: 5, delay: 20);
        } else if (page == AboutPage) {
            Reveal(AboutDetails, .55, 130);
            Reveal(UpdateDetails, .48, 155, delay: 25);
        }
        motion.Begin(this, HandoffBehavior.SnapshotAndReplace, true);
        transition = motion;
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
            new DoubleAnimation(from, y, TimeSpan.FromMilliseconds(165)) {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            } : null);
    }

    private async void PreparePages(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) return;
        // Create templates after the first frame, yielding to input between pages.
        foreach (var page in new[] { ConnectionPage, AppsPage, SettingsPage, AboutPage }) {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!IsVisible || quitting) return;
            if (page.Visibility == Visibility.Visible) continue;
            foreach (UIElement child in page.Children) PrepareControl(child);
        }
    }

    private void PrepareControl(UIElement child)
    {
        if (child.Visibility == Visibility.Collapsed || (child.IsMeasureValid && child.IsArrangeValid) || PageScroll.ViewportWidth <= 0) return;
        var width = PageScroll.ViewportWidth;
        child.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        child.Arrange(new Rect(0, 0, width, child.DesiredSize.Height));
    }
}
