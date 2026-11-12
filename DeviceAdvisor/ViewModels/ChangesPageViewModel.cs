using DeviceAdvisor.Models;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.ViewModels;

/// <summary>"Changes since last scan": the collected section plus the Scan history button on its summary card.</summary>
public sealed class ChangesPageViewModel : SectionPageViewModel
{
    public ChangesPageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        if (section.Cards.FirstOrDefault(c => c.Title == DriftService.SummaryCardTitle) is not { } summary) return;
        // The card belongs to the section and outlives this page, so its buttons are set, not added again.
        summary.Actions.Clear();
        summary.Actions.Add(new CardAction("Scan history", ScanHistory.Glyph, new RelayCommand(() => owner.ShowBlade(BladeFactory.ScanHistoryBlade(owner))), isPrimary: true));
    }
}
