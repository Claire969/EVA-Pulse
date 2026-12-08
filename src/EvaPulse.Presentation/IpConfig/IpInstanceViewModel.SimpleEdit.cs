using System.ComponentModel;
using EvaPulse.Core.Ipv4;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>
/// r5.2.1 — Inline editing in the Simple view. It edits the <b>same</b> typed draft as the Advanced view (same fields,
/// validators, Apply review / confirmation, privilege, rollback and DHCP / static paths): there is no second network
/// configuration path. Opening a field, Enter, focus loss or a mode switch never applies anything; only Apply opens the
/// existing review, where the adapter and every intended change are shown before anything is written. Discard puts the
/// draft back as it was (the active configuration when there is one) and never changes Windows.
/// </summary>
public sealed partial class IpInstanceViewModel
{
    private static readonly HashSet<string> SimpleEditSources =
    [
        nameof(AddressText), nameof(MaskText), nameof(GatewayText), nameof(Dns1Text), nameof(Dns2Text), nameof(IsDirty),
        nameof(SimpleAddress), nameof(PresentationMode), nameof(IsBusy),
    ];

    private static readonly string[] SimpleEditNames =
    [
        nameof(SimpleDraftChanged), nameof(SimpleAddressDraft), nameof(SimpleMaskDraft), nameof(SimpleGatewayDraft),
        nameof(SimpleDnsDraft), nameof(SimpleDraftNotice), nameof(SimpleEditing), nameof(IsEditingAddress),
        nameof(IsEditingMask), nameof(IsEditingGateway), nameof(IsEditingDns), nameof(ShowSimpleDraftActions),
    ];

    private DraftField? _simpleEditing;
    private SimpleBaseline? _simpleBaseline;

    /// <summary>The field opened for inline editing in the Simple view (null: none). DNS opens both DNS fields.</summary>
    public DraftField? SimpleEditing => _simpleEditing;

    public bool IsEditingAddress => _simpleEditing == DraftField.Address;

    public bool IsEditingMask => _simpleEditing == DraftField.Mask;

    public bool IsEditingGateway => _simpleEditing == DraftField.Gateway;

    public bool IsEditingDns => _simpleEditing is DraftField.Dns1 or DraftField.Dns2;

    /// <summary>Double-click on a value, or its ✎ button (keyboard): opens that field. Edits the draft only.</summary>
    public RelayCommand<DraftField> BeginSimpleEditCommand => _beginSimpleEdit ??= new RelayCommand<DraftField>(BeginSimpleEdit);

    /// <summary>Enter / Escape / focus loss: closes the field. The draft is kept, nothing is applied.</summary>
    public RelayCommand EndSimpleEditCommand => _endSimpleEdit ??= new RelayCommand(() => SetSimpleEditing(null));

    /// <summary>Discard: the draft goes back to what it was before (never changes the network configuration).</summary>
    public RelayCommand DiscardSimpleDraftCommand => _discardSimpleDraft ??= new RelayCommand(DiscardSimpleDraft);

    private RelayCommand<DraftField>? _beginSimpleEdit;
    private RelayCommand? _endSimpleEdit;
    private RelayCommand? _discardSimpleDraft;

    /// <summary>
    /// The draft differs from its reference: the active configuration when there is one, else the draft as it was when
    /// Simple editing started. An unchanged draft offers no Apply.
    /// </summary>
    public bool SimpleDraftChanged => SimpleReference() is { } reference ? reference != DraftNow() : IsDirty;

    /// <summary>Apply / Discard are shown only for a changed draft.</summary>
    public bool ShowSimpleDraftActions => SimpleDraftChanged;

    /// <summary>Draft value of a row when it differs from the reference (shown under the value as "→ draft"); else null.</summary>
    public string? SimpleAddressDraft => DraftDiffers(DraftField.Address) ? AddressText : null;

    public string? SimpleMaskDraft => DraftDiffers(DraftField.Mask) ? MaskText : null;

    public string? SimpleGatewayDraft => DraftDiffers(DraftField.Gateway) ? (GatewayText.Length == 0 ? "none" : GatewayText) : null;

    public string? SimpleDnsDraft => DraftDiffers(DraftField.Dns1) || DraftDiffers(DraftField.Dns2)
        ? string.Join(", ", new[] { Dns1Text, Dns2Text }.Where(t => t.Length > 0)) is { Length: > 0 } list ? list : "none"
        : null;

    /// <summary>
    /// What applying this draft would mean, before the review: a DHCP interface becomes static; DNS servers beyond the two
    /// draft fields are not kept; values shown are last known. Null when there is nothing to say.
    /// </summary>
    public string? SimpleDraftNotice
    {
        get
        {
            if (!SimpleDraftChanged)
            {
                return null;
            }

            var notes = new List<string>();
            if (_snapshot?.AddressMode == Ipv4Mode.Automatic)
            {
                notes.Add("This interface uses DHCP: applying sets a static configuration. The review shows every change first.");
            }

            if (_snapshot is { DnsServers.Count: > 2 } snap)
            {
                notes.Add($"{snap.DnsServers.Count} DNS servers are active now; a static configuration keeps the two shown here.");
            }

            if (!IsSimpleCurrent)
            {
                notes.Add("The values shown are not current: this is a draft only.");
            }

            return notes.Count == 0 ? null : string.Join(" ", notes);
        }
    }

    private DraftValues? SimpleReference() => CurrentValues() ?? _simpleBaseline?.Values;

    private bool DraftDiffers(DraftField field) =>
        SimpleReference() is { } reference && !string.Equals(reference.Get(field) ?? string.Empty, DraftNow().Get(field) ?? string.Empty, StringComparison.Ordinal);

    private void BeginSimpleEdit(DraftField field)
    {
        if (_adapter is null)
        {
            return;
        }

        if (_simpleBaseline is null || !SimpleDraftChanged)
        {
            _simpleBaseline = new SimpleBaseline(DraftNow(), _follow, DraftNote, IsDirty);
        }

        SetSimpleEditing(field);
    }

    private void DiscardSimpleDraft()
    {
        if (CurrentValues() is { } current)
        {
            LoadValues(current, "Draft discarded — back to the active configuration; nothing changed on Windows", follow: true);
        }
        else if (_simpleBaseline is { } baseline)
        {
            LoadValues(baseline.Values, baseline.Note, baseline.Follow);
            IsDirty = baseline.Dirty;
        }

        _simpleBaseline = null;
        SetSimpleEditing(null);
        StatusText = "Draft discarded — nothing was changed on Windows.";
        RaiseSimpleEdit();
    }

    private void SetSimpleEditing(DraftField? field)
    {
        if (_simpleEditing == field)
        {
            return;
        }

        _simpleEditing = field;
        RaiseSimpleEdit();
    }

    private void OnSimpleEditSource(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PresentationMode))
        {
            _simpleEditing = null; // the draft stays; only the open field closes
        }

        if (e.PropertyName is { } name && SimpleEditSources.Contains(name))
        {
            RaiseSimpleEdit();
        }
    }

    private void RaiseSimpleEdit()
    {
        foreach (var name in SimpleEditNames)
        {
            OnPropertyChanged(name);
        }
    }

    private sealed record SimpleBaseline(DraftValues Values, bool Follow, string Note, bool Dirty);
}
