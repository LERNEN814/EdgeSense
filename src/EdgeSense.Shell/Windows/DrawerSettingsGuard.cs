namespace EdgeSense.Shell.Windows;

internal enum SettingsInputSourceKind
{
    Other = 0,
    EditableTextBox = 1,
    ReadOnlyTextBox = 2,
    CheckOrRadio = 3,
    ComboBoxDropdownToggle = 4,
    ComboBoxSelection = 5,
    Slider = 6,
    ScrollBar = 7,
    ProgressBar = 8
}

/// <summary>
/// Tracks whether the Settings tab has genuine unsaved user edits so non-input chrome events
/// (ScrollBar, ProgressBar, ComboBox dropdown toggle) never block idle recycle, while real unsaved
/// edits are preserved when hiding and reopening the Settings tab.
/// </summary>
internal sealed class DrawerSettingsGuard
{
    private bool _populatedOnce;
    private bool _hasUnsavedGeneralEdits;

    public bool HasUnsavedGeneralEdits => _hasUnsavedGeneralEdits;

    public bool IsDirty(bool anySecretDirty) => _hasUnsavedGeneralEdits || anySecretDirty;

    public bool RecordInputChange(SettingsInputSourceKind sourceKind, bool isPopulating, bool isSettingsVisible)
    {
        if (isPopulating || !isSettingsVisible)
        {
            return false;
        }

        if (sourceKind is not (SettingsInputSourceKind.EditableTextBox or
                               SettingsInputSourceKind.CheckOrRadio or
                               SettingsInputSourceKind.ComboBoxSelection or
                               SettingsInputSourceKind.Slider))
        {
            return false;
        }

        _hasUnsavedGeneralEdits = true;
        return true;
    }

    public void MarkPopulated()
    {
        _populatedOnce = true;
        _hasUnsavedGeneralEdits = false;
    }

    public bool ShouldRepopulateOnTabOpen(bool anySecretDirty) =>
        !_populatedOnce || (!_hasUnsavedGeneralEdits && !anySecretDirty);
}
