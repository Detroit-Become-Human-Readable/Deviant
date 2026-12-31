using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Deviant.Desktop;

public partial class SceneView
{
    private ScrollViewer linkedScroll = null!;

    private void InitializeLinkedLayout()
    {
        // Measure the existing docked pane at its natural height. Its two nested star
        // grids otherwise divide only the space left after *all* wrapped headers.
        var pane = (DockPanel)LinkedScriptStatus.Parent;
        var tab = SceneInspectorTabs.Items.OfType<TabItem>().Single(item => ReferenceEquals(item.Content,pane));
        tab.Content = null;
        linkedScroll = new ScrollViewer
        {
            Content = pane,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false
        };
        AutomationProperties.SetName(linkedScroll,"Linked scripts and cutscenes");
        linkedScroll.SizeChanged += (_,_) => SizeLinkedLists();
        linkedScroll.PreviewMouseWheel += RouteLinkedWheel;
        ScrollViewer.SetHorizontalScrollBarVisibility(LinkedTimelineList,ScrollBarVisibility.Auto);
        LinkedTimelineList.SizeChanged += (_,_) => RevealTimelineRow();
        LinkedScriptRowsList.MinHeight = 74;
        LinkedTimelineList.MinHeight = 88;
        LinkedTimelineActions.MinHeight = 110;
        LinkedScriptDetails.MinHeight = 130;
        SizeLinkedLists();
        UpdateLinkedPagers();
        tab.Content = linkedScroll;
    }

    private void RevealTimelineRow()
    {
        var list = LinkedTimelineList;
        if (list.SelectedItem is not LinkedTimelineRow row || list.Visibility!=Visibility.Visible) return;
        if (list.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item)
        {
            list.ScrollIntoView(row);
            return;
        }
        // A normal BringIntoView request can stop at the outer pane. Keep the
        // list's own logical viewport on the selected occurrence across reflow.
        for (DependencyObject? node=item; node!=null && node!=list; node=ParentOf(node))
        {
            if (node is not ScrollViewer viewer) continue;
            if (!viewer.CanContentScroll || VirtualizingPanel.GetScrollUnit(list)!=ScrollUnit.Item)
            {
                list.ScrollIntoView(row);
                return;
            }
            double index=list.SelectedIndex;
            double last=viewer.VerticalOffset+Math.Max(1,viewer.ViewportHeight)-1;
            if (index<viewer.VerticalOffset) viewer.ScrollToVerticalOffset(index);
            else if (index>last) viewer.ScrollToVerticalOffset(viewer.VerticalOffset+index-last);
            return;
        }
    }

    private void UpdateLinkedPagers()
    {
        // Keep the counts, but don't make the user scroll past two rows of disabled buttons.
        LinkedScriptPrevious.Visibility = LinkedScriptNext.Visibility =
            linkedFiltered.Length>LinkedPageSize ? Visibility.Visible : Visibility.Collapsed;
        LinkedTimelinePrevious.Visibility = LinkedTimelineNext.Visibility =
            conditionRequest==null && LinkedTimelineList.SelectedItem is LinkedTimelineRow row &&
            row.Timeline.Actions.Count>TimelineActionPageSize ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SizeLinkedLists()
    {
        // Keep inner viewports finite for recycling, even on the outer scroll axis.
        double height = linkedScroll.ActualHeight;
        LinkedScriptRowsList.MaxHeight = Math.Clamp(height*.24,88,300);
        LinkedTimelineList.MaxHeight = Math.Clamp(height*.24,100,232);
        LinkedTimelineActions.MaxHeight = Math.Clamp(height*.30,130,330);
        LinkedScriptDetails.MaxHeight = Math.Clamp(height*.52,160,540);
        if (conditionPanel!=null) conditionPanel.MaxHeight = Math.Clamp(height-50,170,640);
    }

    private static DependencyObject? ParentOf(DependencyObject child) =>
        child is Visual ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);

    private void RouteLinkedWheel(object sender,MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta==0 || Keyboard.Modifiers!=ModifierKeys.None) return;
        bool atEdge=false;
        for (var node=e.OriginalSource as DependencyObject;node!=null;node=ParentOf(node))
        {
            if (node is not ScrollViewer scroll) continue;
            if (e.Delta>0 ? scroll.VerticalOffset>0 : scroll.VerticalOffset<scroll.ScrollableHeight)
            {
                // Leave normal list scrolling alone. Hand the wheel to the next
                // scrollable parent only when an inner viewer would swallow it.
                if (atEdge)
                {
                    scroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice,e.Timestamp,e.Delta)
                        { RoutedEvent=Mouse.MouseWheelEvent });
                    e.Handled=true;
                }
                return;
            }
            if (scroll==linkedScroll) return;
            atEdge=true;
        }
    }

    private void RevealLinked(FrameworkElement target)
    {
        if (linkedScroll==null || target.Visibility!=Visibility.Visible || !target.IsDescendantOf(linkedScroll)) return;
        linkedScroll.UpdateLayout();
        if (linkedScroll.ViewportHeight<=0 || linkedScroll.ScrollableHeight<=0) return;
        double top=target.TranslatePoint(default,linkedScroll).Y;
        double overflow=top+target.ActualHeight-linkedScroll.ViewportHeight;
        if (top<0 || target.ActualHeight>linkedScroll.ViewportHeight)
            linkedScroll.ScrollToVerticalOffset(linkedScroll.VerticalOffset+top);
        else if (overflow>0)
            linkedScroll.ScrollToVerticalOffset(linkedScroll.VerticalOffset+overflow);
    }
}
