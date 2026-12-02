using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DoodleDrive.Helpers;

/// <summary>
/// Petites animations réutilisables (propriétés attachées), pour une interface plus fluide :
/// <list type="bullet">
/// <item><c>Anim.PageTransition</c> : fondu + léger glissement quand le contenu d'un ContentControl change (changement de menu).</item>
/// <item><c>Anim.FadeVisible</c> : remplace un binding de Visibility ; apparition/disparition en fondu + glissement (<c>Anim.SlideFrom</c>).</item>
/// <item><c>Anim.HoverScale</c> : léger zoom au survol (cartes de la grille).</item>
/// <item><c>Anim.HoverLift</c> : la carte se soulève de quelques pixels au survol.</item>
/// </list>
/// Respecte le réglage Windows « Effets d'animation » : s'il est désactivé, tout est instantané.
/// </summary>
public static class Anim
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };

    /// <summary>Animations activées dans Windows (Paramètres → Accessibilité → Effets visuels).</summary>
    private static bool Enabled => SystemParameters.ClientAreaAnimation;

    private static Duration Ms(double ms) => new(TimeSpan.FromMilliseconds(ms));

    // ============================== Transition de page ==============================
    public static readonly DependencyProperty PageTransitionProperty = DependencyProperty.RegisterAttached(
        "PageTransition", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnPageTransitionChanged));

    public static bool GetPageTransition(DependencyObject d) => (bool)d.GetValue(PageTransitionProperty);
    public static void SetPageTransition(DependencyObject d, bool value) => d.SetValue(PageTransitionProperty, value);

    private static void OnPageTransitionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ContentControl cc || e.NewValue is not true) return;
        DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl))
            .AddValueChanged(cc, (_, _) => PlayPageEntry(cc));
    }

    private static void PlayPageEntry(FrameworkElement el)
    {
        if (!Enabled) return;
        var t = EnsureTranslate(el);
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, Ms(260)) { EasingFunction = EaseOut });
        el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Ms(220)) { EasingFunction = EaseOut });
    }

    // ============================== Apparition / disparition ==============================
    public static readonly DependencyProperty FadeVisibleProperty = DependencyProperty.RegisterAttached(
        "FadeVisible", typeof(bool), typeof(Anim), new PropertyMetadata(true, OnFadeVisibleChanged));

    public static bool GetFadeVisible(DependencyObject d) => (bool)d.GetValue(FadeVisibleProperty);
    public static void SetFadeVisible(DependencyObject d, bool value) => d.SetValue(FadeVisibleProperty, value);

    /// <summary>Décalage vertical (px) d'où l'élément arrive : positif = depuis le bas.</summary>
    public static readonly DependencyProperty SlideFromProperty = DependencyProperty.RegisterAttached(
        "SlideFrom", typeof(double), typeof(Anim), new PropertyMetadata(12.0));

    public static double GetSlideFrom(DependencyObject d) => (double)d.GetValue(SlideFromProperty);
    public static void SetSlideFrom(DependencyObject d, double value) => d.SetValue(SlideFromProperty, value);

    private static void OnFadeVisibleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el) return;
        var show = (bool)e.NewValue;

        // Premier affichage (pas encore chargé) ou animations coupées : état direct, sans animation.
        if (!el.IsLoaded || !Enabled)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = 1;
            el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var t = EnsureTranslate(el);
        var slide = GetSlideFrom(el);
        if (show)
        {
            el.Visibility = Visibility.Visible;
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slide, 0, Ms(240)) { EasingFunction = EaseOut });
            el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Ms(200)) { EasingFunction = EaseOut });
        }
        else
        {
            var fade = new DoubleAnimation(el.Opacity, 0, Ms(150)) { EasingFunction = EaseIn };
            fade.Completed += (_, _) =>
            {
                // Toujours caché à la fin de l'animation ? (on a pu le ré-afficher entre-temps)
                if (!GetFadeVisible(el)) el.Visibility = Visibility.Collapsed;
            };
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, slide / 2, Ms(150)) { EasingFunction = EaseIn });
            el.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    // ============================== Survol : zoom ==============================
    public static readonly DependencyProperty HoverScaleProperty = DependencyProperty.RegisterAttached(
        "HoverScale", typeof(double), typeof(Anim), new PropertyMetadata(1.0, OnHoverScaleChanged));

    public static double GetHoverScale(DependencyObject d) => (double)d.GetValue(HoverScaleProperty);
    public static void SetHoverScale(DependencyObject d, double value) => d.SetValue(HoverScaleProperty, value);

    private static void OnHoverScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el || e.OldValue is double old && old != 1.0) return; // abonné une seule fois
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.MouseEnter += (_, _) => AnimateScale(el, GetHoverScale(el));
        el.MouseLeave += (_, _) => AnimateScale(el, 1.0);
    }

    private static void AnimateScale(FrameworkElement el, double to)
    {
        var s = EnsureScale(el);
        if (!Enabled) { s.ScaleX = s.ScaleY = to; return; }
        var a = new DoubleAnimation(to, Ms(160)) { EasingFunction = EaseOut };
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    // ============================== Survol : soulèvement ==============================
    public static readonly DependencyProperty HoverLiftProperty = DependencyProperty.RegisterAttached(
        "HoverLift", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnHoverLiftChanged));

    public static bool GetHoverLift(DependencyObject d) => (bool)d.GetValue(HoverLiftProperty);
    public static void SetHoverLift(DependencyObject d, bool value) => d.SetValue(HoverLiftProperty, value);

    private static void OnHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el || e.NewValue is not true) return;
        el.MouseEnter += (_, _) => AnimateLift(el, -2);
        el.MouseLeave += (_, _) => AnimateLift(el, 0);
    }

    private static void AnimateLift(FrameworkElement el, double to)
    {
        var t = EnsureTranslate(el);
        if (!Enabled) { t.Y = to; return; }
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(to, Ms(160)) { EasingFunction = EaseOut });
    }

    // ============================== Transformations partagées ==============================
    // Un même élément peut cumuler glissement (TranslateTransform) et zoom (ScaleTransform) :
    // on garde un TransformGroup [Scale, Translate] unique par élément.
    private static TransformGroup EnsureGroup(FrameworkElement el)
    {
        if (el.RenderTransform is TransformGroup g && g.Children.Count == 2
            && g.Children[0] is ScaleTransform && g.Children[1] is TranslateTransform)
            return g;
        g = new TransformGroup();
        g.Children.Add(new ScaleTransform(1, 1));
        g.Children.Add(new TranslateTransform(0, 0));
        el.RenderTransform = g;
        return g;
    }

    private static ScaleTransform EnsureScale(FrameworkElement el) => (ScaleTransform)EnsureGroup(el).Children[0];
    private static TranslateTransform EnsureTranslate(FrameworkElement el) => (TranslateTransform)EnsureGroup(el).Children[1];
}
