using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TopBar.Models;
using WpfButton = System.Windows.Controls.Button;
using WpfPoint = System.Windows.Point;

namespace TopBar.Helpers
{
    /// <summary>
    /// Hiệu ứng nhẹ khi nhấn nút trên thanh TopBar (Standard / ScaleBounce / Glow / Ripple),
    /// không dùng Timer và không giữ tài nguyên sau khi animation kết thúc.
    /// </summary>
    public static class ClickEffectBehavior
    {
        public static readonly DependencyProperty ModeProperty =
            DependencyProperty.RegisterAttached(
                "Mode",
                typeof(ClickEffectMode),
                typeof(ClickEffectBehavior),
                new PropertyMetadata(ClickEffectMode.ScaleBounce, OnModeChanged));

        public static ClickEffectMode GetMode(DependencyObject obj) => (ClickEffectMode)obj.GetValue(ModeProperty);
        public static void SetMode(DependencyObject obj, ClickEffectMode value) => obj.SetValue(ModeProperty, value);

        private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not WpfButton btn) return;

            btn.PreviewMouseLeftButtonDown -= OnButtonPreviewMouseDown;
            if ((ClickEffectMode)e.NewValue != ClickEffectMode.Standard)
            {
                btn.PreviewMouseLeftButtonDown += OnButtonPreviewMouseDown;
            }
        }

        private static void OnButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not WpfButton btn) return;
            ClickEffectMode mode = GetMode(btn);
            if (mode == ClickEffectMode.Standard) return;

            switch (mode)
            {
                case ClickEffectMode.ScaleBounce:
                    PlayScaleBounce(btn, 0.90, 130);
                    break;
                case ClickEffectMode.Glow:
                    PlayOpacityFlash(btn, 0.55, 160);
                    break;
                case ClickEffectMode.Ripple:
                    PlayScaleBounce(btn, 1.07, 150);
                    PlayOpacityFlash(btn, 0.70, 150);
                    break;
            }
        }

        private static void PlayScaleBounce(FrameworkElement el, double targetScale, int ms)
        {
            el.RenderTransformOrigin = new WpfPoint(0.5, 0.5);
            if (el.RenderTransform is not ScaleTransform st || st.IsFrozen)
            {
                st = new ScaleTransform(1.0, 1.0);
                el.RenderTransform = st;
            }

            var anim = new DoubleAnimation(1.0, targetScale, TimeSpan.FromMilliseconds(ms / 2.0))
            {
                AutoReverse = true,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }

        private static void PlayOpacityFlash(FrameworkElement el, double targetOpacity, int ms)
        {
            var anim = new DoubleAnimation(1.0, targetOpacity, TimeSpan.FromMilliseconds(ms / 2.0))
            {
                AutoReverse = true,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            el.BeginAnimation(UIElement.OpacityProperty, anim);
        }
    }
}
