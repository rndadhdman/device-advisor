using System.Windows;
using System.Windows.Controls;
using DeviceAdvisor.Models;
using DeviceAdvisor.ViewModels;

namespace DeviceAdvisor.Views;

public partial class ExportDialog : Window
{
    public sealed class SectionChoice : ObservableObject
    {
        private bool _isSelected;

        public SectionChoice(ReportSection section, bool selected)
        {
            Key = section.Key;
            Title = section.Title;
            Glyph = section.Glyph;
            var rows = section.Cards.Sum(c => c.Table?.Rows.Count ?? 0);
            Hint = rows >= 100 ? $"({rows} rows)" : "";
            _isSelected = selected;
        }

        public string Key { get; }
        public string Title { get; }
        public string Glyph { get; }
        public string Hint { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => Set(ref _isSelected, value);
        }
    }

    private readonly List<SectionChoice> _choices;

    /// <summary>The format chosen last time in this session, offered first next time.</summary>
    private static Services.ReportFormat _lastFormat = Services.ReportFormat.Pdf;

    public ExportDialog(IEnumerable<ReportSection> sections)
    {
        InitializeComponent();
        Services.ThemeService.Track(this);
        // Services, processes and scheduled tasks are very long, transient tables; leave them off by default.
        _choices = sections.Select(s => new SectionChoice(s, s.Key is not ("services" or "processes" or "tasks"))).ToList();
        SectionList.ItemsSource = _choices;
        FormatBox.SelectedIndex = (int)_lastFormat;
        UpdateSummary();
    }

    public List<string> SelectedKeys => _choices.Where(c => c.IsSelected).Select(c => c.Key).ToList();

    public Services.ReportFormat SelectedFormat =>
        FormatBox.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<Services.ReportFormat>(tag, out var f) ? f : Services.ReportFormat.Pdf;

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatHint is null) return;
        FormatHint.Text = SelectedFormat switch
        {
            Services.ReportFormat.Html => "One self-contained page: opens in any browser, no scripts",
            Services.ReportFormat.Json => "Every value, for scripts and RMM tools",
            _ => "Paged, with a cover and contents"
        };
    }

    public bool OpenAfterExport => OpenAfter.IsChecked == true;

    private void SelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var c in _choices) c.IsSelected = true;
        UpdateSummary();
    }

    private void SelectNone(object sender, RoutedEventArgs e)
    {
        foreach (var c in _choices) c.IsSelected = false;
        UpdateSummary();
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e) => UpdateSummary();

    private void UpdateSummary()
    {
        var n = _choices.Count(c => c.IsSelected);
        SelectionSummary.Text = $"{n} of {_choices.Count} sections selected";
        ExportButton.IsEnabled = n > 0;
    }

    private void Export(object sender, RoutedEventArgs e)
    {
        _lastFormat = SelectedFormat;
        DialogResult = true;
        Close();
    }
}
