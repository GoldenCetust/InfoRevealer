using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace InfoRevealer.Behaviors
{
    public static class ScrollViewerBehavior
    {
        public static readonly DependencyProperty EnableMouseWheelProperty =
            DependencyProperty.RegisterAttached("EnableMouseWheel", typeof(bool),
            typeof(ScrollViewerBehavior), new PropertyMetadata(false, OnEnableMouseWheelChanged));

        public static bool GetEnableMouseWheel(DependencyObject obj) => (bool)obj.GetValue(EnableMouseWheelProperty);
        public static void SetEnableMouseWheel(DependencyObject obj, bool value) => obj.SetValue(EnableMouseWheelProperty, value);

        private static void OnEnableMouseWheelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ScrollViewer sv)
            {
                if ((bool)e.NewValue)
                    sv.PreviewMouseWheel += OnPreviewMouseWheel;
                else
                    sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            }
        }

        private static void OnPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            var sv = sender as ScrollViewer;
            if (sv == null) return;

            // If mouse is over a child ScrollViewer, let it handle the wheel natively
            var originalSource = e.OriginalSource as DependencyObject;
            if (originalSource != null)
            {
                var current = originalSource;
                while (current != null && current != sv)
                {
                    if (current is ScrollViewer childSv && childSv != sv)
                        return; // pass through to child ScrollViewer
                    current = VisualTreeHelper.GetParent(current);
                }
            }

            sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        }
    }
}
