using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// One Windows 11 Settings row: a card with an optional 16 px icon (or a 24 px picture), a header and a description on
/// the left, and its control (the content) on the right. The look is the implicit style in <c>App.xaml</c>. Give the
/// control inside the row an <c>AutomationProperties.Name</c> matching the header.
/// </summary>
/// <remarks>
/// Copied from Leaf Calendar's <c>Controls/SettingRow.cs</c>. WinUI 2.8 has no SettingsCard. Leaf Mail changes three
/// things: <see cref="Picture"/> takes an element (the account avatar, with its ring and badge) in place of an image,
/// <see cref="HeaderId"/> and <see cref="DescriptionId"/> give the two texts AutomationIds, and
/// <see cref="IsError"/> shows the description in the critical color.
/// </remarks>
public sealed partial class SettingRow : ContentControl
{
    /// <summary>Identifies <see cref="Header"/>.</summary>
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingRow), new PropertyMetadata(""));

    /// <summary>Identifies <see cref="Description"/>.</summary>
    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata("", OnDescriptionChanged));

    /// <summary>Identifies <see cref="Glyph"/>.</summary>
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(SettingRow), new PropertyMetadata("", OnGlyphChanged));

    /// <summary>Identifies <see cref="DescriptionVisibility"/>.</summary>
    public static readonly DependencyProperty DescriptionVisibilityProperty =
        DependencyProperty.Register(nameof(DescriptionVisibility), typeof(Visibility), typeof(SettingRow), new PropertyMetadata(Visibility.Collapsed));

    /// <summary>Identifies <see cref="IconVisibility"/>.</summary>
    public static readonly DependencyProperty IconVisibilityProperty =
        DependencyProperty.Register(nameof(IconVisibility), typeof(Visibility), typeof(SettingRow), new PropertyMetadata(Visibility.Collapsed));

    /// <summary>Identifies <see cref="Picture"/>.</summary>
    public static readonly DependencyProperty PictureProperty =
        DependencyProperty.Register(nameof(Picture), typeof(object), typeof(SettingRow), new PropertyMetadata(null, OnPictureChanged));

    /// <summary>Identifies <see cref="PictureVisibility"/>.</summary>
    public static readonly DependencyProperty PictureVisibilityProperty =
        DependencyProperty.Register(nameof(PictureVisibility), typeof(Visibility), typeof(SettingRow), new PropertyMetadata(Visibility.Collapsed));

    private string _headerId      = "";
    private string _descriptionId = "";
    private bool _isError;

    /// <summary>The setting's name, in sentence case.</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>One or two plain sentences under the header; hidden when empty.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>A Segoe Fluent Icons glyph for the left edge; no icon when empty.</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>A 24 px element for the left edge, such as an account avatar; set it with an empty <see cref="Glyph"/>. None when null.</summary>
    public object? Picture
    {
        get => GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    /// <summary>Shown when <see cref="Picture"/> is set (for the template).</summary>
    public Visibility PictureVisibility
    {
        get => (Visibility)GetValue(PictureVisibilityProperty);
        private set => SetValue(PictureVisibilityProperty, value);
    }

    /// <summary>Shown when <see cref="Description"/> has text (for the template).</summary>
    public Visibility DescriptionVisibility
    {
        get => (Visibility)GetValue(DescriptionVisibilityProperty);
        private set => SetValue(DescriptionVisibilityProperty, value);
    }

    /// <summary>Shown when <see cref="Glyph"/> has text (for the template).</summary>
    public Visibility IconVisibility
    {
        get => (Visibility)GetValue(IconVisibilityProperty);
        private set => SetValue(IconVisibilityProperty, value);
    }

    /// <summary>The AutomationId of the header text, such as <c>AccountEmail_1</c>; none when empty.</summary>
    public string HeaderId
    {
        get => _headerId;
        set
        {
            _headerId = value;
            ApplyIds();
        }
    }

    /// <summary>True to show the description in the critical color, such as the error of an account.</summary>
    public bool IsError
    {
        get => _isError;
        set
        {
            _isError = value;
            ShowDescriptionState();
        }
    }

    /// <summary>The AutomationId of the description text, such as <c>AccountStatus_1</c>; none when empty.</summary>
    public string DescriptionId
    {
        get => _descriptionId;
        set
        {
            _descriptionId = value;
            ApplyIds();
        }
    }

    /// <inheritdoc />
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        ApplyIds();
        ShowDescriptionState();
    }

    private void ShowDescriptionState() => VisualStateManager.GoToState(this, _isError ? "DescriptionError" : "DescriptionNormal", false);

    // The ids can come before or after the template.
    private void ApplyIds()
    {
        if (GetTemplateChild("HeaderText") is TextBlock header)
        {
            AutomationProperties.SetAutomationId(header, _headerId);
        }

        if (GetTemplateChild("DescriptionText") is TextBlock description)
        {
            AutomationProperties.SetAutomationId(description, _descriptionId);
        }
    }

    private static void OnDescriptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SettingRow)d).DescriptionVisibility = string.IsNullOrEmpty(e.NewValue as string) ? Visibility.Collapsed : Visibility.Visible;

    private static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SettingRow)d).IconVisibility = string.IsNullOrEmpty(e.NewValue as string) ? Visibility.Collapsed : Visibility.Visible;

    private static void OnPictureChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SettingRow)d).PictureVisibility = e.NewValue is null ? Visibility.Collapsed : Visibility.Visible;
}
