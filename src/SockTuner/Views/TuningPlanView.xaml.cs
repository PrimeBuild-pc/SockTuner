using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;

namespace SockTuner.Views;

public sealed record TuningPreset(string Name, TuningArea Area, string Description)
{
    // Any overlap, not every flag: a preset spanning two areas ("Power & wake") must show a
    // property that belongs to either of them, not only ones belonging to both.
    public bool Includes(AdapterSettingCapability capability) =>
        Area == TuningArea.None || (capability.Areas & Area) != TuningArea.None;

    public static IReadOnlyList<TuningPreset> All { get; } =
    [
        new("All properties", TuningArea.None, "Everything the selected driver advertises."),
        new("Latency", TuningArea.Latency, "Interrupt moderation, coalescing and the power features that add wake-up delay."),
        new("Bandwidth", TuningArea.Throughput, "Offloads, buffers, frame size and flow control."),
        new("Power & wake", TuningArea.Power | TuningArea.Wake, "Energy saving, sleep offloads and wake-on-LAN."),
        new("Wi-Fi radio", TuningArea.WiFiRadio, "Band, channel width, roaming and transmit power."),
        new("VLAN & identity", TuningArea.Vlan | TuningArea.Identity, "Tagging, VLAN ID, MAC address and MTU.")
    ];
}

/// <summary>One editable row: a driver-advertised property plus the value the user proposes.</summary>
public sealed class CapabilityRow : INotifyPropertyChanged
{
    private string _proposedValue;

    public CapabilityRow(AdapterSettingCapability capability)
    {
        Capability = capability;
        _proposedValue = capability.CurrentValue;
        Options = capability.Choices.Select(choice => choice.RegistryValue).ToArray();
    }

    public AdapterSettingCapability Capability { get; }
    public IReadOnlyList<string> Options { get; }
    public ChangeSource Source { get; set; } = ChangeSource.Manual;

    public string ProposedValue
    {
        get => _proposedValue;
        set
        {
            if (string.Equals(_proposedValue, value, StringComparison.Ordinal)) return;
            _proposedValue = value ?? string.Empty;
            Source = ChangeSource.Manual;
            Notify();
            Notify(nameof(HasChange));
        }
    }

    public bool HasChange => !string.Equals(ProposedValue, Capability.CurrentValue, StringComparison.Ordinal);

    public void Reset() => ProposedValue = Capability.CurrentValue;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class TuningPlanView : UserControl
{
    private const string ConfirmationWord = "APPLY";

    private readonly TransactionAuditStore _auditStore = new();
    private readonly ElevatedWorkerClient _worker = new();
    private readonly ObservableCollection<CapabilityRow> _rows = [];

    // Device-level changes — enabling an adapter, its power management — sent here from the
    // Interfaces tab. They are not NDIS keywords on one adapter, so they cannot live in _rows,
    // but they go through exactly the same preview, confirmation, audit and rollback path. There
    // is one write path in this app and this is it.
    private readonly List<ChangeRequest> _deviceChanges = [];
    private IReadOnlyList<AdapterSettingCapability> _capabilities = [];
    private ChangePlan? _preparedPlan;
    private string? _capabilityError;

    public TuningPlanView()
    {
        InitializeComponent();
        PresetComboBox.ItemsSource = TuningPreset.All;
        PresetComboBox.SelectedIndex = 0;
        UseCaseComboBox.ItemsSource = UseCaseProfiles.All;
        UseCaseComboBox.SelectedIndex = 0;
        CapabilityGrid.ItemsSource = _rows;
        RefreshAuditHistory();
    }

    /// <summary>Keeps the switch in step with consent granted or withdrawn anywhere else.</summary>
    public void ShowLiveChanges(bool accepted) => LiveChangesSwitch.IsChecked = accepted;

    /// <summary>
    /// On asks the same alpha risk notice as the first apply; off withdraws consent, after which every
    /// write path (plan, resolvers, interrupts) asks again.
    /// </summary>
    private void LiveChangesSwitch_Click(object sender, RoutedEventArgs e)
    {
        var problem = default(string);
        var saved = LiveChangesSwitch.IsChecked == true
            ? WriteConsentDialog.Ensure(out problem)
            : WriteConsentDialog.Revoke(out problem);
        var accepted = WriteConsent.IsAccepted(AppPreferences.Load());
        if (!saved) ShowLiveChanges(accepted);
        SetStatus(problem ?? (accepted
            ? Loc.T("Live network changes are enabled.")
            : Loc.T("Live network changes are disabled. SockTuner only reads.")));
    }

    /// <summary>Raised when a change was applied or rolled back, so the shell can re-inventory.</summary>
    internal event EventHandler<Guid?>? Applied;

    public bool CanUndoLastChange => LatestReversibleApply() is not null;

    public string RecoverySummary => LatestReversibleApply() switch
    {
        { Outcome: TransactionAuditOutcome.ApplyPending } entry =>
            Loc.F($"Interrupted change: {entry.RecordedAt:g} · {entry.Changes.Count} setting(s) to check."),
        { } entry => Loc.F($"Last reversible change: {entry.RecordedAt:g} · {entry.Changes.Count} setting(s)."),
        null => Loc.T("No change is waiting to be undone.")
    };

    public void SetAdapters(IReadOnlyList<AdapterInfo> adapters)
    {
        var selectedId = (AdapterComboBox.SelectedItem as AdapterInfo)?.Id;
        var candidates = adapters.Where(adapter => Guid.TryParse(adapter.Id, out _)).ToArray();
        AdapterComboBox.ItemsSource = candidates;
        AdapterComboBox.SelectedItem = candidates.FirstOrDefault(adapter => adapter.Id == selectedId)
            ?? candidates.FirstOrDefault(adapter => adapter.NdisSupported)
            ?? candidates.FirstOrDefault();
    }

    /// <summary>
    /// Queues device-level changes for the next preview. Each one is resolved and validated here,
    /// against the adapters this machine actually has, so a request naming a device that is not
    /// present is dropped rather than carried into a plan. Returns how many were accepted.
    /// </summary>
    public int ProposeDeviceChanges(IReadOnlyList<ChangeRequest> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var resolve = DeviceResolver();
        var accepted = 0;
        foreach (var change in changes)
        {
            try
            {
                var specification = resolve(change.SettingId, change.TargetId);
                specification.ResolveAddress(change.TargetId);
                // A null value is a removal (a QoS policy, a firewall rule): valid only where absent is a real state.
                if (change.ProposedValue is { } value) specification.Validate(value);
                else if (!specification.SupportsAbsentValue) continue;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or KeyNotFoundException)
            {
                continue;
            }

            // One pending change per setting per device: proposing twice replaces, never stacks.
            _deviceChanges.RemoveAll(item =>
                string.Equals(item.SettingId, change.SettingId, StringComparison.Ordinal)
                && string.Equals(item.TargetId, change.TargetId, StringComparison.OrdinalIgnoreCase));
            _deviceChanges.Add(change);
            accepted++;
        }

        if (accepted > 0)
        {
            InvalidatePlan($"{accepted} device change(s) queued. Preview the plan before applying.");
        }

        return accepted;
    }

    /// <summary>Pending device changes, so another surface can show what is waiting.</summary>
    public int PendingDeviceChangeCount => _deviceChanges.Count;

    private SettingSpecificationResolver DeviceResolver() => SettingSpecifications.From(
        _capabilities,
        globals: null,
        presentAdapters: AdapterStateSpecification.PresentAdapters(),
        adapterKeys: AdapterPowerSavingSpecification.ReadAdapterKeys());

    private void UseCase_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UseCaseComboBox.SelectedItem is not UseCaseProfile profile) return;
        var description = Loc.T(profile.Weights);
        var end = description.IndexOf(". ", StringComparison.Ordinal);
        if (end < 0) end = description.IndexOf('。');
        UseCaseDescriptionText.Text = end < 0 ? description : description[..(end + 1)];
    }

    /// <summary>
    /// Fills the plan below from a preset for the selected adapter, then runs the dry run. Nothing is written:
    /// the same preview, typed confirmation and consent still stand between this and Apply.
    /// </summary>
    private async void LoadUseCase_Click(object sender, RoutedEventArgs e)
    {
        await LoadUseCaseAsync();
        PlanStatusText.BringIntoView();
    }

    /// <summary>
    /// The same as Load preset, for a preset card elsewhere: selects <paramref name="profileId"/> when given.
    /// True when a dry-run plan is ready for <see cref="ApplyAsync"/>; the outcome is in the status either way.
    /// </summary>
    public async Task<bool> LoadUseCaseAsync(string? profileId = null)
    {
        if (profileId is not null)
            UseCaseComboBox.SelectedItem = UseCaseProfiles.All.FirstOrDefault(item => item.Id == profileId);
        if (UseCaseComboBox.SelectedItem is not UseCaseProfile profile
            || AdapterComboBox.SelectedItem is not AdapterInfo adapter || !Guid.TryParse(adapter.Id, out var adapterId))
        {
            SetStatus(Loc.T("Select an adapter first."));
            return false;
        }

        LoadUseCaseButton.IsEnabled = false;
        try
        {
            // WMI and registry reads: off the window's thread.
            var globals = await Task.Run(() => WindowsGlobalSettingInventory.Read().Capabilities);
            var action = UseCaseProfiles.PlanFor(profile, adapterId, _capabilities, globals,
                adapter.InterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211);
            if (!action.AppliesLocally)
            {
                SetStatus(Loc.T("Nothing to change: this adapter already matches the preset."));
                return false;
            }

            var accepted = Propose(action.Changes);
            SetStatus(Loc.F($"{accepted} change(s) from {profile.LocalizedDisplayName} are in the plan. Review the preview, then press Apply.")
                + (SelectedAdapterIsUnverified ? " " + Loc.T("Generic preset: this adapter is not verified.") : string.Empty));
            await PreviewAsync();
            return _preparedPlan is { Changes.Count: > 0 };
        }
        finally { LoadUseCaseButton.IsEnabled = true; }
    }

    /// <summary>
    /// Fills in proposed values for changes suggested elsewhere in the app. It only sets values on
    /// rows the driver already advertises for the selected adapter and that pass their own
    /// validation, and returns how many were accepted — a caller cannot smuggle in a setting that
    /// is not on this adapter, and nothing is applied: the plan still has to be previewed and
    /// confirmed by hand.
    /// </summary>
    public int Propose(IReadOnlyList<ChangeRequest> changes)
    {
        var accepted = 0;
        var elsewhere = new List<ChangeRequest>();
        foreach (var change in changes)
        {
            if (change.ProposedValue is not { } value) continue;
            var row = _rows.FirstOrDefault(item =>
                string.Equals(item.Capability.SettingId, change.SettingId, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(change.TargetId, out var target) && item.Capability.AdapterId == target);
            if (row is null)
            {
                // Not a row of the selected adapter: a Windows setting (multimedia scheduler, a global
                // offload switch, device power management) or another adapter's property. These take
                // the device path, which validates them against the live specification just the same.
                elsewhere.Add(change);
                continue;
            }

            var text = value.ToString();
            try
            {
                row.Capability.Validate(text);
            }
            catch (Exception exception) when (exception is ArgumentOutOfRangeException or InvalidOperationException)
            {
                continue;
            }

            row.ProposedValue = text;
            row.Source = change.Source;
            accepted++;
        }

        if (accepted > 0)
        {
            InvalidatePlan($"{accepted} proposed value(s) filled in. Preview the plan before applying.");
        }

        return accepted + (elsewhere.Count == 0 ? 0 : ProposeDeviceChanges(elsewhere));
    }

    /// <summary>
    /// Reads back every setting this app has written and reports the ones something else has since
    /// changed. Read-only: it opens the same stores the preview uses, in their read-only form.
    /// </summary>
    private void CheckDrift_Click(object sender, RoutedEventArgs e) => CheckForDrift();

    internal void ShowRecoveryHistory()
    {
        RecoveryHistory.IsExpanded = true;
        Dispatcher.InvokeAsync(RecoveryHistory.BringIntoView, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public void CheckForDrift()
    {
        try
        {
            var store = new CompositeSettingStore(
                WindowsRegistrySettingStore.CreateReadOnly(), new CimAdapterSettingStore());
            var resolve = DeviceResolver();

            var drift = SettingDriftAnalyzer.Compare(
                _auditStore.Load(),
                (settingId, targetId) =>
                {
                    var address = resolve(settingId, targetId).ResolveAddress(targetId);
                    return store.ReadAsync(address, CancellationToken.None).GetAwaiter().GetResult();
                });

            DriftGrid.ItemsSource = drift;
            DriftSummaryText.Text = SettingDriftAnalyzer.Summarise(drift);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException
                                          or KeyNotFoundException or System.IO.IOException)
        {
            DriftGrid.ItemsSource = null;
            DriftSummaryText.Text = Loc.F($"Drift check failed: {exception.Message}");
        }
    }

    private void FindLeftovers_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var adapters = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => Guid.TryParse(adapter.Id, out _))
                .Select(adapter => (Guid.Parse(adapter.Id), adapter.Name))
                .ToArray();
            var found = NetworkLeftoverScanner.Scan(Microsoft.Win32.Registry.LocalMachine, adapters, _auditStore.Load(),
                !string.IsNullOrEmpty(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName));
            LeftoverGrid.ItemsSource = found;
            LeftoverSummaryText.Text = found.Count == 0
                ? Loc.T("None of the checked values differ from the Windows default.")
                : Loc.F($"{found.Count} item(s) differ from the Windows default. That alone does not make them harmful: select only what you want to restore.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                          or System.Security.SecurityException
                                          or System.Net.NetworkInformation.NetworkInformationException)
        {
            LeftoverGrid.ItemsSource = null;
            LeftoverSummaryText.Text = Loc.F($"Check failed: {exception.Message}");
        }
    }

    private void Leftover_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RestoreLeftoversButton.IsEnabled = LeftoverGrid.SelectedItems.OfType<NetworkLeftover>().Any(item => item.CanRestore);

    /// <summary>Only queues: the same preview, consent, apply and Undo as any other change follow.</summary>
    private async void RestoreLeftovers_Click(object sender, RoutedEventArgs e)
    {
        var requests = LeftoverGrid.SelectedItems.OfType<NetworkLeftover>()
            .Where(item => item.CanRestore)
            .Select(item => new ChangeRequest(item.SettingId!, item.TargetId, null))
            .ToArray();
        if (ProposeDeviceChanges(requests) == 0) return;
        await PreviewAsync();
        PlanStatusText.BringIntoView();
    }

    private void ReloadCapabilities_Click(object sender, RoutedEventArgs e) => LoadCapabilities();

    private void Adapter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowVerification();
        LoadCapabilities();
    }

    /// <summary>Raised when the user asks to send a hardware report for the selected adapter.</summary>
    public event EventHandler? ReportAdapterRequested;

    private void ReportAdapter_Click(object sender, RoutedEventArgs e) => ReportAdapterRequested?.Invoke(this, EventArgs.Empty);

    private bool SelectedAdapterIsUnverified =>
        AdapterComboBox.SelectedItem is AdapterInfo adapter && AdapterVerificationCatalog.For(adapter) == AdapterVerification.Unverified;

    /// <summary>A verified adapter says so quietly; an unknown one says so clearly and says what the preset then is.</summary>
    private void ShowVerification()
    {
        var verification = AdapterComboBox.SelectedItem is AdapterInfo adapter ? AdapterVerificationCatalog.For(adapter) : AdapterVerification.NotApplicable;
        VerificationBadge.Visibility = verification == AdapterVerification.NotApplicable ? Visibility.Collapsed : Visibility.Visible;
        ReportAdapterButton.Visibility = VerificationHintText.Visibility =
            verification == AdapterVerification.Unverified ? Visibility.Visible : Visibility.Collapsed;
        var verified = verification == AdapterVerification.Verified;
        VerificationBadgeText.Text = Loc.T(verified ? "Verified adapter" : "Adapter not verified");
        var brush = (System.Windows.Media.Brush)FindResource(verified ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        VerificationBadgeText.Foreground = VerificationBadge.BorderBrush = brush;
        VerificationHintText.Text = Loc.T("The preset may include experimental changes for this adapter.");
    }

    private void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyPresetFilter();
    }

    /// <summary>
    /// The keyword, the trade-off and the full accepted range for the selected property. They used
    /// to be grid columns, where nine columns in a thousand pixels left them two characters wide.
    /// </summary>
    private void Capability_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CapabilityGrid.SelectedItem is not CapabilityRow row)
        {
            CapabilityDetail.Visibility = Visibility.Collapsed;
            return;
        }

        CapabilityDetail.Visibility = Visibility.Visible;
        var capability = row.Capability;
        CapabilityDetailHeadingText.Text =
            Loc.F($"{capability.DisplayName}  ·  {capability.Keyword}  ·  {capability.Risk} risk  ·  {capability.AreasDisplay}");
        CapabilityDetailText.Text =
            Loc.F($"Accepted: {capability.ConstraintDisplay}{Environment.NewLine}Trade-off: {capability.TradeOff}")
            + (capability.WriteRestriction is { } restriction ? Environment.NewLine + restriction : string.Empty);
    }

    private void LoadCapabilities()
    {
        var result = WindowsAdapterCapabilityInventory.Read();
        _capabilities = result.Capabilities;
        _capabilityError = result.Error;
        ApplyPresetFilter();
        if (_preparedPlan is not null)
            InvalidatePlan("Capabilities reloaded; rebuild the preview before applying.");
    }

    private void ApplyPresetFilter()
    {
        _rows.Clear();
        if (AdapterComboBox.SelectedItem is not AdapterInfo adapter
            || !Guid.TryParse(adapter.Id, out var adapterId))
        {
            CapabilitySummaryText.Text = Loc.T("Select an adapter to list its driver-advertised properties.");
            return;
        }

        var preset = PresetComboBox.SelectedItem as TuningPreset ?? TuningPreset.All[0];
        var forAdapter = _capabilities.Where(capability => capability.AdapterId == adapterId).ToArray();
        foreach (var capability in forAdapter.Where(preset.Includes))
        {
            _rows.Add(new CapabilityRow(capability));
        }

        CapabilitySummaryText.Text = forAdapter.Length == 0
            ? Loc.F($"{adapter.Name} advertises no writable advanced properties. This is normal for virtual and filter adapters.")
            : Loc.F($"{_rows.Count} of {forAdapter.Length} advertised propert(ies) match “{preset.Name}”. "
              + $"{forAdapter.Count(item => item.IsModifiedFromDefault)} currently differ from the driver default.")
              + (_capabilityError is null ? string.Empty : Loc.F($" Partial inventory: {_capabilityError}"));
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
        => ClearProposals();

    public void ClearProposals()
    {
        foreach (var row in _rows) row.Reset();
        var devices = _deviceChanges.Count;
        _deviceChanges.Clear();
        InvalidatePlan(devices == 0
            ? "Proposals discarded."
            : $"Proposals discarded, including {devices} queued device change(s).");
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        await PreviewAsync();
        PlanStatusText.BringIntoView();
    }

    /// <summary>The same dry run as the Preview button; applying is still the separate, confirmed step.</summary>
    public async Task PreviewAsync()
    {
        var requests = _rows.Where(row => row.HasChange)
            .Select(row => new ChangeRequest(row.Capability.SettingId, row.Capability.AdapterId.ToString(), row.ProposedValue, row.Source))
            .Concat(_deviceChanges)
            .ToArray();
        if (requests.Length == 0)
        {
            InvalidatePlan("Change at least one proposed value first.");
            return;
        }

        try
        {
            // Preview reads through a read-only store: nothing here can write.
            _preparedPlan = await PreparePlanAsync(requests);
            PlanPreviewGrid.ItemsSource = _preparedPlan.Changes;
            if (PlanPreviewGrid.HasItems) PlanPreviewGrid.SelectedIndex = 0;

            // A remote session makes any link-dropping change worth a deliberate act, even one the
            // plan would otherwise apply on a single click: the cost of being wrong is the machine.
            var remote = RemoteSessionGuard.WarningFor(_preparedPlan.Changes);
            var needsConfirmation = _preparedPlan.Changes.Any(change => change.RequiresExplicitConfirmation) || remote is not null;
            ConfirmationText.IsEnabled = needsConfirmation;
            ConfirmationText.Text = string.Empty;
            ApplyButton.IsEnabled = _preparedPlan.Changes.Count > 0;
            SetStatus(
                Loc.F($"Dry run at {_preparedPlan.CreatedAt:T}: {_preparedPlan.Changes.Count} effective change(s). "
                + $"Applying restarts each affected adapter, which briefly drops its link.")
                + (remote is null ? string.Empty : Environment.NewLine + remote));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                          or KeyNotFoundException)
        {
            InvalidatePlan($"Preview refused: {exception.Message}");
        }
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyAsync(ConfirmationText.Text);

    private Task<ChangePlan> PreparePlanAsync(IReadOnlyList<ChangeRequest> requests) =>
        new SettingTransactionService(DeviceResolver()).PrepareAsync(requests,
            new CompositeSettingStore(WindowsRegistrySettingStore.CreateReadOnly(), new CimAdapterSettingStore()),
            CancellationToken.None);

    internal async Task<bool> ApplyTemporaryChangeAsync(ChangeRequest change, Action<string> showStatus)
    {
        ChangePlan plan;
        try
        {
            plan = await PreparePlanAsync([change]);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException
                                          or IOException or UnauthorizedAccessException)
        {
            showStatus(Loc.F($"Preview refused: {exception.Message}"));
            return false;
        }

        if (plan.Changes.Count == 0)
        {
            showStatus(Loc.T("The requested Windows Update limit is already set."));
            return false;
        }

        return await ApplyPlanAsync(plan, string.Empty, refreshPlan: false);
    }

    /// <summary>The dry-run plan Apply would write, for a compact preview elsewhere. Null until previewed.</summary>
    public ChangePlan? PreparedPlan => _preparedPlan;

    /// <summary>The word a high-risk, experimental or remote plan needs typed before it is applied.</summary>
    public static string ConfirmationKeyword => ConfirmationWord;

    public AdapterInfo? SelectedAdapter => AdapterComboBox.SelectedItem as AdapterInfo;

    /// <summary>
    /// Applies the previewed plan: the same typed confirmation, consent, experimental warning and
    /// elevated worker whichever surface asks. True only when the worker reports success.
    /// </summary>
    public async Task<bool> ApplyAsync(string confirmation)
    {
        if (_preparedPlan is not { Changes.Count: > 0 } plan)
        {
            InvalidatePlan("Build a preview before applying.");
            return false;
        }

        return await ApplyPlanAsync(plan, confirmation, refreshPlan: true);
    }

    private async Task<bool> ApplyPlanAsync(ChangePlan plan, string confirmation, bool refreshPlan)
    {
        var remoteWarning = RemoteSessionGuard.WarningFor(plan.Changes);
        if ((plan.Changes.Any(change => change.RequiresExplicitConfirmation) || remoteWarning is not null)
            && !string.Equals(confirmation.Trim(), ConfirmationWord, StringComparison.Ordinal))
        {
            SetStatus(remoteWarning is null
                ? Loc.F($"This plan contains high-risk or experimental changes; type {ConfirmationWord} to confirm.")
                : Loc.F($"{remoteWarning} Type {ConfirmationWord} to confirm anyway."));
            return false;
        }

        if (!EnsureWriteConsent()) return false;

        if (plan.Changes.Any(change => change.Definition.Evidence == EvidenceLevel.Experimental || change.Source == ChangeSource.ExperimentalProfile)
            && AppMessageBox.Show(Loc.T("This plan includes experimental settings or templates not fully tested on this hardware/driver. Supported values do not guarantee better performance. Record a baseline, repeat the same test after applying, and roll back if worse. Continue?"),
                Loc.T("Experimental settings"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return false;

        var request = ElevatedChange.Request(WorkerOperationKind.Apply, plan.Changes.Select(change =>
            ElevatedChange.Operation(change.Address.SettingId, change.Address.TargetId, change.Before, change.After, change.Source)));

        return await RunWorkerAsync(request, "Apply", refreshPlan);
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (TransactionAuditGrid.SelectedItem is not TransactionAuditEntry entry)
        {
            SetStatus(Loc.T("Select an audit entry to roll back."));
            return;
        }

        RollbackStatusText.Text = string.Empty;
        StatusChanged += ShowRollbackStatus;
        try { await RollbackAsync(entry); }
        finally { StatusChanged -= ShowRollbackStatus; }

        void ShowRollbackStatus(object? sender, string value) => RollbackStatusText.Text = value;
    }

    public async Task<bool> UndoLatestChangeAsync()
    {
        var entry = LatestReversibleApply();
        if (entry is null)
        {
            SetStatus(Loc.T("No change is waiting to be undone."));
            return false;
        }

        return await RollbackAsync(entry);
    }

    internal TransactionAuditEntry? LatestReversibleApply(Func<TransactionAuditEntry, bool>? matches = null) =>
        TransactionAuditStore.FindLatestReversibleApply(_auditStore.Load(), matches);

    internal async Task<bool> RollbackAsync(TransactionAuditEntry entry, bool confirm = true, bool refreshPlan = true)
    {
        if (!TransactionAuditStore.IsReversibleApply(entry, _auditStore.Load()))
        {
            SetStatus(Loc.T("This operation is no longer available for Undo."));
            return false;
        }

        var settingIds = entry.Changes.Select(change => change.SettingId).Distinct().ToArray();
        var settings = string.Join(", ", settingIds.Take(5)) + (settingIds.Length > 5 ? ", …" : string.Empty);
        if ((confirm && AppMessageBox.Show(
                Loc.F($"Undo the operation from {entry.RecordedAt:g} ({entry.Changes.Count} setting(s))? Settings: {settings}. Recovery can restart affected adapters and briefly interrupt connectivity."),
                Loc.T("Confirm rollback"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            || !EnsureWriteConsent())
        {
            return false;
        }

        // Rollback inverts the recorded change: the value it wrote becomes what we expect to
        // find, and the value it captured beforehand becomes what we restore.
        var request = ElevatedChange.Request(WorkerOperationKind.Rollback, entry.Changes.Select(change =>
            ElevatedChange.Operation(
                change.SettingId,
                change.TargetId,
                new StoredSettingValue(change.After.Exists, change.After.Value),
                new StoredSettingValue(change.Before.Exists, change.Before.Value),
                ChangeSource.Recovery))) with
        { UndoOf = entry.Id };

        return await RunWorkerAsync(request, "Rollback", refreshPlan);
    }

    internal IReadOnlyList<TransactionAuditEntry> ReadAuditHistory() => _auditStore.Load();

    private bool _workerBusy;

    private async Task<bool> RunWorkerAsync(ElevatedWorkerRequest request, string operation, bool refreshPlan)
    {
        if (_workerBusy) return false;
        _workerBusy = true;
        SetStatus(Loc.T("Working…"));
        ApplyButton.IsEnabled = false;
        try
        {
            var response = await ElevatedChange.RunAsync(
                _worker.ExecuteAsync, request, $"tuning.{operation.ToLowerInvariant()}", SetStatus,
                message => Loc.F($"{operation} failed: {message}"));
            if (response is not null) SetStatus($"{operation}: {response.Status}");

            RefreshAuditHistory();
            if (refreshPlan)
            {
                _preparedPlan = null;
                PlanPreviewGrid.ItemsSource = null;
                ConfirmationText.Text = string.Empty;
                ConfirmationText.IsEnabled = false;
                LoadCapabilities();
            }

            if (response?.Success == true && refreshPlan) Applied?.Invoke(this, response.AppliedTransactionId);
            return response?.Success == true;
        }
        finally
        {
            _workerBusy = false;
            ApplyButton.IsEnabled = _preparedPlan is { Changes.Count: > 0 };
        }
    }

    private bool EnsureWriteConsent()
    {
        if (WriteConsentDialog.Ensure(out var problem)) return true;
        SetStatus(problem!);
        return false;
    }

    private void RefreshAuditHistory()
    {
        var entries = _auditStore.Load();
        TransactionAuditGrid.ItemsSource = entries;
        AuditSummaryText.Text = Loc.T(entries.Count == 0
            ? "No transactions recorded."
            : "Select an applied entry to restore its previous values.");
    }

    private void InvalidatePlan(string status)
    {
        _preparedPlan = null;
        PlanPreviewGrid.ItemsSource = null;
        ApplyButton.IsEnabled = false;
        ConfirmationText.IsEnabled = false;
        SetStatus(status);
    }

    /// <summary>Every plan status line, so a preset card can show the same words as the plan.</summary>
    public event EventHandler<string>? StatusChanged;

    private void SetStatus(string value)
    {
        PlanStatusText.Text = value;
        StatusChanged?.Invoke(this, value);
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(PlanStatusText)
            ?? new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(PlanStatusText);
        peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
}
