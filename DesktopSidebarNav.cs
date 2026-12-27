using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Controller navigation for Playnite Desktop's sidebar, and for the pages it opens (RecompNite, statistics,
    /// other add-on views).
    ///   Left at the left edge of the library or a page   enter the sidebar
    ///   Sidebar: Up / Down, A opens, Right / B           back to the page
    ///   Page: D-pad moves between what can be clicked (buttons, filters, cover tiles), scrolling as needed
    ///         A presses it; B closes the page's own panel (Escape), otherwise goes to the sidebar
    /// </summary>
    public static partial class DesktopControllerNav
    {
        private enum PadKey { Up, Down, Left, Right, Confirm, Back }

        private static bool _sidebarMode;
        private static FrameworkElement _sidebarStop;
        private static FrameworkElement _pageStop;
        private static FrameworkElement _pageReturn;        // the tile a side panel was opened from
        private static Rect _pageRect = Rect.Empty;         // where _pageStop was, in case the page rebuilds it
        private static AdornerLayer _pageLayer;
        private static Adorner _pageAdorner;

        private sealed class PageHighlight : Adorner
        {
            public PageHighlight(UIElement el) : base(el) { IsHitTestVisible = false; }

            protected override void OnRender(DrawingContext dc)
            {
                var size = AdornedElement.RenderSize;
                var fill = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
                var pen = new Pen(Brushes.White, 2);
                dc.DrawRoundedRectangle(fill, pen, new Rect(-1, -1, size.Width + 2, size.Height + 2), 4, 4);
            }
        }

        private sealed class PageTarget
        {
            public FrameworkElement E;
            public Rect R;
            public ScrollViewer Inner, Outer;
            public bool ClippedX;
        }

        /// <summary>True when the sidebar or a sidebar page took the key; false leaves it to the library navigation.</summary>
        private static bool PageNav(PadKey key)
        {
            try
            {
                if (_topBarMode && (key == PadKey.Confirm || key == PadKey.Back || key == PadKey.Left || key == PadKey.Right))
                    return false;
                var window = GetForegroundPlayniteWindow();
                if (window == null) return false;

                if (_sidebarMode)
                {
                    SidebarKey(window, key);
                    return true;
                }

                if (!IsSidebarPage(window))
                {
                    if (_pageStop != null) ClearPageStop();
                    return false;
                }

                ExitDetailsMode();
                ExitGroupHeaderMode();
                if (_topBarMode) ExitTopBarMode();
                PageKey(window, key);
                return true;
            }
            catch (Exception ex)
            {
                Breadcrumb.Write("PageNav failed: " + ex.Message);
                return false;
            }
        }

        private static void ExitPageNav()
        {
            _sidebarMode = false;
            _sidebarStop = null;
            ClearPageStop();
        }

        private static void ClearPageHighlight()
        {
            try { if (_pageLayer != null && _pageAdorner != null) _pageLayer.Remove(_pageAdorner); }
            catch { }
            _pageLayer = null;
            _pageAdorner = null;
        }

        private static void ClearPageStop()
        {
            ClearPageHighlight();
            _pageStop = null;
            _pageReturn = null;
            _pageRect = Rect.Empty;
        }

        private static void Outline(FrameworkElement el)
        {
            ClearPageHighlight();
            if (el == null) return;
            try { el.BringIntoView(); } catch { }
            // after scrolling into view has been laid out
            el.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!PadInput.Active || !IsUsable(el)) return;
                    if (!ReferenceEquals(el, _sidebarMode ? _sidebarStop : _pageStop)) return;
                    ClearPageHighlight();
                    var layer = AdornerLayer.GetAdornerLayer(el);
                    if (layer == null) return;
                    _pageAdorner = new PageHighlight(el);
                    layer.Add(_pageAdorner);
                    _pageLayer = layer;
                }
                catch { }
            }), DispatcherPriority.Background);
        }

        private static void SetPageStop(Window window, FrameworkElement el)
        {
            _pageStop = el;
            Outline(el);
            try { el.UpdateLayout(); _pageRect = RectIn(el, window); } catch { }
        }

        // ---- what is on screen ----

        /// <summary>A view other than the game library is showing: no row or group of Playnite's game list is visible.</summary>
        private static bool IsSidebarPage(Window window)
        {
            foreach (var e in FindVisualChildren<FrameworkElement>(window))
            {
                if (!(e is ListBoxItem) && !(e is GroupItem)) continue;
                if (!IsUsable(e)) continue;
                object data = e.DataContext;
                Guid id;
                var group = data as CollectionViewGroup;
                if (group != null)
                {
                    if (TryGetFirstGameId(group, out id)) return false;
                    continue;
                }
                if (data == null || !TryGetGameId(data, out id)) continue;
                // Playnite's own entries only: add-on pages list games too.
                string assembly = data.GetType().Assembly.GetName().Name;
                if (assembly == "Playnite" || assembly == "Playnite.SDK" || assembly == "Playnite.DesktopApp")
                    return false;
            }
            return SidebarItems(window).Count > 0;
        }

        private static List<FrameworkElement> SidebarItems(Window window)
        {
            return FindVisualChildren<ButtonBase>(window)
                .Where(b => b.GetType().Name == "SidebarItem" && IsUsable(b) && b.IsEnabled)
                .Cast<FrameworkElement>()
                .OrderBy(b => GetPosition(b, window).Y).ThenBy(b => GetPosition(b, window).X)
                .ToList();
        }

        private static Rect RectIn(FrameworkElement e, Window window)
        {
            var p = GetPosition(e, window);
            return double.IsNaN(p.X) || double.IsNaN(p.Y) ? Rect.Empty : new Rect(p.X, p.Y, e.ActualWidth, e.ActualHeight);
        }

        private static bool InsideAny<T>(DependencyObject d) where T : DependencyObject
        {
            return FindVisualParent<T>(d) != null;
        }

        /// <summary>Everything on the page that can be clicked.</summary>
        private static List<PageTarget> PageTargets(Window window)
        {
            var found = new List<FrameworkElement>();
            var items = new List<FrameworkElement>();
            foreach (var e in FindVisualChildren<FrameworkElement>(window))
            {
                if (e is ButtonBase)
                {
                    if (e is RepeatButton || e.GetType().Name == "SidebarItem") continue;
                    if (InsideAny<ComboBox>(e) || InsideAny<ScrollBar>(e)) continue;
                }
                else if (e is ListBoxItem || e is TabItem || e is TreeViewItem) { items.Add(e); continue; }
                // custom clickable panels (RecompNite's cover tiles) show a hand pointer
                else if (!(e is ComboBox || e is TextBox || e.Cursor == Cursors.Hand)) continue;

                if (!IsUsable(e) || !e.IsEnabled || EffectiveOpacity(e) <= 0.05) continue;
                if (InsideAny<ButtonBase>(e)) continue;
                if (e.Cursor == Cursors.Hand && !(e is ButtonBase) && FindVisualChildren<ButtonBase>(e).Any()) continue;
                found.Add(e);
            }
            var chosen = new HashSet<DependencyObject>(found);
            foreach (var item in items)
                if (IsUsable(item) && item.IsEnabled && !FindVisualChildren<FrameworkElement>(item).Any(c => chosen.Contains(c)))
                    found.Add(item);

            var list = new List<PageTarget>();
            foreach (var e in found)
            {
                var r = RectIn(e, window);
                if (r.IsEmpty || r.Y + r.Height / 2 <= 60) continue;          // Playnite's top bar belongs to LB / RB
                var t = new PageTarget { E = e, R = r };
                double cx = r.X + r.Width / 2;
                for (var s = FindVisualParent<ScrollViewer>(e); s != null; s = FindVisualParent<ScrollViewer>(s))
                {
                    if (InsideAny<TextBox>(s)) continue;
                    if (t.Inner == null) t.Inner = s;
                    t.Outer = s;
                    var view = RectIn(s, window);
                    if (!view.IsEmpty && (cx < view.Left || cx > view.Right)) t.ClippedX = true;
                }
                list.Add(t);
            }

            // A clickable layer over much of the window (a large screenshot) takes everything until it is closed.
            var cover = list.FirstOrDefault(t => IsCover(window, t));
            if (cover != null) return new List<PageTarget> { cover };

            // Page arrows lying on top of the tiles are not stops of their own: moving past the edge scrolls.
            var tiles = list.Where(t => !(t.E is ButtonBase) && t.E.Cursor == Cursors.Hand).ToList();
            list.RemoveAll(t => t.E is ButtonBase && tiles.Any(tile =>
            {
                var o = Rect.Intersect(tile.R, t.R);
                return !o.IsEmpty && o.Width * o.Height > t.R.Width * t.R.Height * 0.5;
            }));
            return list;
        }

        private static bool IsCover(Window window, PageTarget t)
        {
            return !(t.E is ButtonBase) && t.E.Cursor == Cursors.Hand &&
                   t.R.Width * t.R.Height > window.ActualWidth * window.ActualHeight * 0.15;
        }

        // ---- a screenshot shown large ----

        private static int _shotIndex;

        /// <summary>Left / Right: previous / next screenshot. A or B: close it and go back to its thumbnail.</summary>
        private static void ShotKey(Window window, FrameworkElement cover, PadKey key)
        {
            ClearPageHighlight();
            // the thumbnails under the large picture (RecompNite's BrowseShot buttons), left to right
            var thumbs = FindVisualChildren<ButtonBase>(window)
                .Where(b => b.DataContext != null && b.DataContext.GetType().Name == "BrowseShot" && IsUsable(b))
                .Cast<FrameworkElement>().ToList();
            int index = thumbs.IndexOf(_pageStop);
            if (index < 0) index = Math.Max(0, Math.Min(_shotIndex, thumbs.Count - 1));

            if (key == PadKey.Left || key == PadKey.Right)
            {
                if (thumbs.Count < 2) return;
                index = (index + (key == PadKey.Right ? 1 : thumbs.Count - 1)) % thumbs.Count;
                _shotIndex = index;
                var thumb = (ButtonBase)thumbs[index];
                _pageStop = thumb;
                thumb.BringIntoView();
                _pageRect = RectIn(thumb, window);
                Defer(() => Click(thumb));
            }
            else if (key == PadKey.Confirm || key == PadKey.Back)
            {
                var back = index < thumbs.Count ? thumbs[index] : null;
                Defer(() =>
                {
                    cover.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = cover });
                    window.UpdateLayout();
                    if (back != null && IsUsable(back)) SetPageStop(window, back);
                });
            }
        }

        // ---- moving on a page ----

        private static PageTarget CurrentTarget(List<PageTarget> targets)
        {
            var cur = targets.FirstOrDefault(t => ReferenceEquals(t.E, _pageStop));
            if (cur != null || _pageRect.IsEmpty) return cur;
            double x = _pageRect.X + _pageRect.Width / 2, y = _pageRect.Y + _pageRect.Height / 2;
            return targets.Where(t => !t.ClippedX)
                .OrderBy(t => Math.Abs(t.R.X + t.R.Width / 2 - x) + Math.Abs(t.R.Y + t.R.Height / 2 - y)).FirstOrDefault();
        }

        private static PageTarget FirstTarget(List<PageTarget> targets)
        {
            var visible = targets.Where(t => !t.ClippedX).OrderBy(t => t.R.Y).ThenBy(t => t.R.X).ToList();
            return visible.FirstOrDefault(t => !(t.E is ButtonBase) && t.E.Cursor == Cursors.Hand) ?? visible.FirstOrDefault();
        }

        private static void PageKey(Window window, PadKey key)
        {
            var targets = PageTargets(window);
            if (targets.Count == 1 && IsCover(window, targets[0]))
            {
                ShotKey(window, targets[0].E, key);
                return;
            }
            var cur = CurrentTarget(targets);

            var combo = cur?.E as ComboBox;
            if (combo != null && combo.IsDropDownOpen)
            {
                if (key == PadKey.Up) combo.SelectedIndex = Math.Max(0, combo.SelectedIndex - 1);
                else if (key == PadKey.Down) combo.SelectedIndex = Math.Min(combo.Items.Count - 1, combo.SelectedIndex + 1);
                else if (key == PadKey.Confirm || key == PadKey.Back) combo.IsDropDownOpen = false;
                return;
            }

            if (key == PadKey.Back) { PageBack(window, cur); return; }

            if (cur == null)
            {
                var first = FirstTarget(targets);
                if (first != null) SetPageStop(window, first.E);
                else if (key == PadKey.Left) EnterSidebar(window);
                return;
            }

            if (key == PadKey.Confirm)
            {
                if (!ReferenceEquals(cur.E, _pageStop) || _pageAdorner == null) SetPageStop(window, cur.E);
                PageActivate(window, cur.E);
                return;
            }

            bool horizontal = key == PadKey.Left || key == PadKey.Right;
            int sign = key == PadKey.Right || key == PadKey.Down ? 1 : -1;
            var next = horizontal ? MoveHorizontal(window, cur, targets, sign) : MoveVertical(window, cur, targets, sign);
            if (next != null) SetPageStop(window, next.E);
            else if (key == PadKey.Left) EnterSidebar(window);
            else SetPageStop(window, cur.E);
        }

        private static PageTarget MoveHorizontal(Window window, PageTarget cur, List<PageTarget> targets, int sign)
        {
            Func<PageTarget, double> cx = t => t.R.X + t.R.Width / 2;
            Func<PageTarget, bool> beyond = t => !ReferenceEquals(t.E, cur.E) && (cx(t) - cx(cur)) * sign > 4;
            Func<PageTarget, bool> sameRow = t =>
                Math.Min(t.R.Bottom, cur.R.Bottom) - Math.Max(t.R.Top, cur.R.Top) > 0.4 * Math.Min(t.R.Height, cur.R.Height);

            // 1) the same row of the same shelf / list, scrolling it when its end is reached
            for (int attempt = 0; attempt < 3 && cur.Inner != null; attempt++)
            {
                var hit = targets.Where(t => beyond(t) && sameRow(t) && ReferenceEquals(t.Inner, cur.Inner))
                    .OrderBy(t => Math.Abs(cx(t) - cx(cur))).FirstOrDefault();
                if (hit != null) return hit;
                if (!ScrollStep(cur.Inner, sign, 0)) break;
                targets = PageTargets(window);
                var again = targets.FirstOrDefault(t => ReferenceEquals(t.E, cur.E));
                if (again == null) break;
                cur = again;
            }

            // 2) something else in this row, 3) anything wholly on that side (into / out of a side panel)
            var row = targets.Where(t => beyond(t) && sameRow(t) && !t.ClippedX)
                .OrderBy(t => Math.Abs(cx(t) - cx(cur))).FirstOrDefault();
            if (row != null) return row;
            return targets.Where(t => !t.ClippedX && (sign > 0 ? t.R.Left >= cur.R.Right - 4 : t.R.Right <= cur.R.Left + 4))
                .OrderBy(t => Math.Abs(cx(t) - cx(cur)) + 3 * Math.Abs(t.R.Y - cur.R.Y)).FirstOrDefault();
        }

        private static PageTarget MoveVertical(Window window, PageTarget cur, List<PageTarget> targets, int sign)
        {
            Func<List<PageTarget>, bool, PageTarget> pick = (all, sameViewer) =>
            {
                Rect pane = cur.Outer == null ? Rect.Empty : RectIn(cur.Outer, window);
                var beyond = all.Where(t => !ReferenceEquals(t.E, cur.E) && !t.ClippedX &&
                    (sign > 0 ? t.R.Top >= cur.R.Bottom - cur.R.Height * 0.4 && t.R.Top > cur.R.Top + 4
                              : t.R.Bottom <= cur.R.Top + cur.R.Height * 0.4 && t.R.Bottom < cur.R.Bottom - 4) &&
                    (sameViewer ? ReferenceEquals(t.Outer, cur.Outer)
                                : pane.IsEmpty || (t.R.X + t.R.Width / 2 >= pane.Left && t.R.X + t.R.Width / 2 <= pane.Right)))
                    .ToList();
                if (beyond.Count == 0) return null;
                Func<PageTarget, double> edge = t => sign > 0 ? t.R.Top : -t.R.Bottom;
                double nearest = beyond.Min(edge);
                return beyond.Where(t => edge(t) <= nearest + 30)
                    .OrderBy(t => Math.Abs(t.R.X + t.R.Width / 2 - (cur.R.X + cur.R.Width / 2))).First();
            };

            for (int attempt = 0; attempt < 4 && cur.Outer != null; attempt++)
            {
                var hit = pick(targets, true);
                if (hit != null) return hit;
                if (!ScrollStep(cur.Outer, 0, sign)) break;          // rows further on are made as they scroll in
                targets = PageTargets(window);
                var again = targets.FirstOrDefault(t => ReferenceEquals(t.E, cur.E));
                if (again == null) return FirstTarget(targets);
                cur = again;
            }
            return pick(targets, false);
        }

        private static bool ScrollStep(ScrollViewer viewer, int dx, int dy)
        {
            double offset = dx != 0 ? viewer.HorizontalOffset : viewer.VerticalOffset;
            double max = dx != 0 ? viewer.ScrollableWidth : viewer.ScrollableHeight;
            int sign = dx + dy;
            if (sign > 0 ? offset >= max - 0.5 : offset <= 0.5) return false;
            double to = offset + sign * (viewer.CanContentScroll ? 1 : 200);
            if (dx != 0) viewer.ScrollToHorizontalOffset(to); else viewer.ScrollToVerticalOffset(to);
            viewer.UpdateLayout();
            return true;
        }

        // ---- A and B on a page ----

        private static void Click(ButtonBase button)
        {
            var onClick = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
            if (onClick != null) onClick.Invoke(button, null);
            else button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }

        private static void PageActivate(Window window, FrameworkElement el)
        {
            var combo = el as ComboBox;
            if (combo != null) { combo.IsDropDownOpen = true; return; }
            var box = el as TextBox;
            if (box != null) { box.Focus(); Keyboard.Focus(box); return; }
            var item = el as ListBoxItem;
            if (item != null) { item.IsSelected = true; return; }
            var tab = el as TabItem;
            if (tab != null) { tab.IsSelected = true; return; }
            var node = el as TreeViewItem;
            if (node != null) { node.IsSelected = true; node.IsExpanded = true; return; }

            Defer(() =>
            {
                var button = el as ButtonBase;
                if (button != null)
                {
                    if (!button.IsEnabled) return;
                    Click(button);
                    FocusFirstMenuItemSoon();          // for buttons that open a menu (does nothing otherwise)
                    KeepOutline(window, el);
                    return;
                }

                // a clickable panel: what releasing the left mouse button on it would do
                el.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = el });
                FollowSidePanel(window, el);
            });
        }

        /// <summary>A button can rebuild the page (opening a section, a filter): put the outline back.</summary>
        private static void KeepOutline(Window window, FrameworkElement pressed)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                try
                {
                    if (_sidebarMode || !ReferenceEquals(_pageStop, pressed) || !PadInput.Active) return;
                    var targets = PageTargets(window);
                    // the button showed a large picture: no outline, and stay on the button underneath
                    if (targets.Count == 1 && IsCover(window, targets[0])) { ClearPageHighlight(); return; }
                    var next = CurrentTarget(targets);
                    if (next != null) SetPageStop(window, next.E);
                }
                catch { }
            };
            timer.Start();
        }

        /// <summary>A tile that opens a panel beside the list: move into the panel, and let B come back to the tile.</summary>
        private static void FollowSidePanel(Window window, FrameworkElement tile)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                try
                {
                    if (_sidebarMode || !ReferenceEquals(_pageStop, tile) || !PadInput.Active) return;
                    var inPanel = PageTargets(window)
                        .Where(t => t.Outer != null && IsSidePanel(window, t.Outer))
                        .OrderBy(t => t.R.Y).ThenBy(t => t.R.X).ToList();
                    // the first button with words on it (Play, Install) rather than the close cross
                    var target = inPanel.FirstOrDefault(t => t.E is Button && ((t.E as Button).Content as string)?.Length > 2)
                                 ?? inPanel.FirstOrDefault();
                    if (target == null) { Outline(_pageStop); return; }
                    SetPageStop(window, target.E);
                    _pageReturn = tile;
                }
                catch { }
            };
            timer.Start();
        }

        private static bool IsSidePanel(Window window, ScrollViewer viewer)
        {
            var r = RectIn(viewer, window);
            return !r.IsEmpty && r.X > window.ActualWidth * 0.4 && r.Width >= 300 && r.Height >= window.ActualHeight * 0.5;
        }

        private static void PageBack(Window window, PageTarget cur)
        {
            var source = cur?.E ?? PageTargets(window).Select(t => t.E).FirstOrDefault();
            var presentation = PresentationSource.FromVisual(window);
            if (source != null && presentation != null)
            {
                // the page closes its own panel or screenshot on Escape
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, presentation, Environment.TickCount, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                source.RaiseEvent(escape);
                if (escape.Handled)
                {
                    var back = _pageReturn;
                    _pageReturn = null;
                    ClearPageHighlight();
                    Defer(() =>
                    {
                        window.UpdateLayout();
                        if (back != null && IsUsable(back)) SetPageStop(window, back);
                        else
                        {
                            var targets = PageTargets(window);
                            var next = CurrentTarget(targets) ?? FirstTarget(targets);
                            if (next != null) SetPageStop(window, next.E);
                        }
                    });
                    return;
                }
            }
            EnterSidebar(window);
        }

        // ---- the sidebar ----

        private static FrameworkElement SelectedSidebarItem(List<FrameworkElement> items)
        {
            foreach (var item in items)
            {
                var data = item.DataContext;
                var selected = data?.GetType().GetProperty("Selected")?.GetValue(data, null);
                if (selected is bool && (bool)selected) return item;
            }
            // themes dim the views that are not showing
            return items.OrderByDescending(i => EffectiveOpacity(i)).FirstOrDefault();
        }

        private static bool EnterSidebar(Window window)
        {
            var items = SidebarItems(window);
            if (items.Count == 0) return false;
            ExitDetailsMode();
            ExitGroupHeaderMode();
            ExitTopBarMode();
            ClearPageHighlight();
            _sidebarMode = true;
            _sidebarStop = SelectedSidebarItem(items);
            Outline(_sidebarStop);
            return true;
        }

        private static void SidebarKey(Window window, PadKey key)
        {
            var items = SidebarItems(window);
            if (items.Count == 0) { ExitPageNav(); return; }
            int index = items.IndexOf(_sidebarStop);
            if (index < 0) index = Math.Max(0, items.IndexOf(SelectedSidebarItem(items)));
            bool onRight = GetPosition(items[0], window).X > window.ActualWidth / 2;

            if (key == PadKey.Up || key == PadKey.Down)
            {
                index = Math.Max(0, Math.Min(items.Count - 1, index + (key == PadKey.Up ? -1 : 1)));
                _sidebarStop = items[index];
                Outline(_sidebarStop);
            }
            else if (key == PadKey.Confirm)
            {
                var button = (ButtonBase)items[index];
                ClearPageStop();
                _sidebarStop = button;
                Defer(() => { Click(button); Defer(() => Outline(button)); });
            }
            else if (key == PadKey.Back || key == (onRight ? PadKey.Left : PadKey.Right))
            {
                _sidebarMode = false;
                _sidebarStop = null;
                ClearPageHighlight();
                if (!IsSidebarPage(window)) return;                   // the library keeps its own selection
                var targets = PageTargets(window);
                var next = CurrentTarget(targets) ?? FirstTarget(targets);
                if (next != null) SetPageStop(window, next.E);
            }
        }
    }
}
