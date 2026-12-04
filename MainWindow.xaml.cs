using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using Clippy.Models;
using Clippy.Services;
using Windows.ApplicationModel.DataTransfer;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;

namespace Clippy;

public partial class MainWindow : Window
{
    private readonly SettingsStore settingsStore = new();
    private readonly StartupRegistration startupRegistration = new();
    private readonly TextTransformService transforms = new();
    private readonly OllamaTranslationService translation = new(new HttpClient { Timeout = TimeSpan.FromMinutes(3) });
    private readonly ObservableCollection<TextMacro> macros = [];
    private AppSettings settings;
    private TextMacro? selectedMacro;
    private bool macroChangesPending;
    private bool updatingMacroName;
    private WindowState lastNonMinimizedState = WindowState.Normal;
    private IntPtr pasteTargetWindow;
    private readonly DispatcherTimer historyRefreshTimer;
    private bool historyRefreshPending;
    private bool historyRefreshRunning;
    private bool historyFullReloadPending;
    private readonly ObservableCollection<HistoryEntry> historyEntries = [];
    private readonly HashSet<string> unsupportedHistoryIds = [];
    private ContextMenu? openHistoryMenu;

    public string ConfiguredHotkey => settings.ActivationHotkey;
    public bool NormalizeClipboardNewlines => settings.NormalizeClipboardNewlines;
    public bool PreferCaretForWindowPlacement => settings.WindowPlacement != "Mouse";

    public MainWindow()
    {
        InitializeComponent();
        settings = settingsStore.LoadSettings();
        LocalizationManager.Apply(settings.UiLanguage);
        ThemeManager.Apply(settings.Theme);
        PopulateSettingsControls();
        foreach (var macro in settingsStore.LoadMacros()) macros.Add(macro);
        MacroList.ItemsSource = macros;
        HistoryList.ItemsSource = historyEntries;
        historyRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        historyRefreshTimer.Tick += HistoryRefreshTimer_Tick;
        WinClipboard.HistoryChanged += OnClipboardHistoryChanged;
        Loaded += async (_, _) => await RefreshHistoryAsync();
    }

    private void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    public void StartInTray()
    {
        ShowInTaskbar = false;
        Show();
        Hide();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            HideToTray();
            return;
        }

        lastNonMinimizedState = WindowState;
    }

    public void RestoreFromTray()
    {
        var restoreState = lastNonMinimizedState;
        var historyWasAlreadySelected = ReferenceEquals(MainTabs.SelectedItem, HistoryTab);
        var anchor = restoreState == WindowState.Maximized
            ? (System.Windows.Point?)null
            : WindowPlacementService.GetAnchor(PreferCaretForWindowPlacement);
        WindowState = restoreState;
        if (anchor is { } position) WindowPlacementService.PlaceNearAnchor(this, position);
        MainTabs.SelectedIndex = 0;
        // Remember the window the user was working in so a history item can be pasted back into it.
        var foreground = PasteService.GetForegroundWindowHandle();
        if (foreground != new WindowInteropHelper(this).Handle) pasteTargetWindow = foreground;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        Activate();
        if (historyWasAlreadySelected) _ = RefreshHistoryAsync();
    }

    public void ReportClipboardNormalizerStatus(string message)
    {
        FooterStatus.Text = message;
    }

    public bool ConfirmPendingMacroChanges()
    {
        if (!macroChangesPending) return true;

        RestoreFromTray();

        var result = MessageBox.Show(
            this,
            LocalizationManager.T("MacroPendingQuestion"),
            LocalizationManager.T("UnsavedMacros"),
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Cancel) return false;
        if (result == MessageBoxResult.No) return true;
        return TrySaveMacros(showSuccess: false);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (Application.Current is App { IsExiting: true } app)
        {
            WinClipboard.HistoryChanged -= OnClipboardHistoryChanged;
            historyRefreshTimer.Stop();
            app.StopClipboardTextAutoNormalizer();
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e) => await RefreshHistoryAsync(fullReload: true);

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!WinClipboard.ClearHistory())
            {
                HistoryStatus.Text = LocalizationManager.T("HistoryClearFailed");
                return;
            }
            await RefreshHistoryAsync();
            FooterStatus.Text = LocalizationManager.T("HistoryCleared");
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = LocalizationManager.Format("HistoryClearError", ex.Message);
        }
    }

    private async Task DeleteHistoryEntryAsync(HistoryEntry entry)
    {
        try
        {
            if (!WinClipboard.DeleteItemFromHistory(entry.Item))
            {
                HistoryStatus.Text = LocalizationManager.T("HistoryDeleteFailed");
                return;
            }
            await RefreshHistoryAsync();
            FooterStatus.Text = LocalizationManager.T("HistoryDeleted");
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = LocalizationManager.Format("HistoryDeleteError", ex.Message);
        }
    }

    private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.OriginalSource, MainTabs)) return;
        if (ReferenceEquals(MainTabs.SelectedItem, HistoryTab))
            await RefreshHistoryAsync();
    }

    private void OnClipboardHistoryChanged(object? sender, ClipboardHistoryChangedEventArgs e) =>
        Dispatcher.InvokeAsync(ScheduleHistoryRefresh);

    // Coalesce bursts of history notifications and defer them while the history cannot be refreshed safely.
    private void ScheduleHistoryRefresh()
    {
        historyRefreshPending = true;
        historyRefreshTimer.Stop();
        if (CanRefreshHistoryNow()) historyRefreshTimer.Start();
    }

    private bool CanRefreshHistoryNow() =>
        IsVisible && WindowState != WindowState.Minimized &&
        ReferenceEquals(MainTabs.SelectedItem, HistoryTab) && openHistoryMenu is null;

    private async void HistoryRefreshTimer_Tick(object? sender, EventArgs e)
    {
        historyRefreshTimer.Stop();
        if (CanRefreshHistoryNow()) await RefreshHistoryAsync(historyFullReloadPending);
    }

    // Reads only the content of history items that are not shown yet; existing cards are reused by history item ID.
    private async Task RefreshHistoryAsync(bool fullReload = false)
    {
        if (historyRefreshRunning)
        {
            historyRefreshPending = true;
            historyFullReloadPending |= fullReload;
            return;
        }

        historyRefreshRunning = true;
        historyRefreshPending = false;
        historyFullReloadPending = false;
        try
        {
            await LoadHistoryAsync(fullReload);
        }
        finally
        {
            historyRefreshRunning = false;
            if (historyRefreshPending) ScheduleHistoryRefresh();
        }
    }

    private async Task LoadHistoryAsync(bool fullReload)
    {
        if (fullReload || historyEntries.Count == 0)
            HistoryStatus.Text = LocalizationManager.T("HistoryLoading");
        try
        {
            if (!WinClipboard.IsHistoryEnabled())
            {
                historyEntries.Clear();
                unsupportedHistoryIds.Clear();
                HistoryStatus.Text = LocalizationManager.T("HistoryDisabled");
                return;
            }

            var result = await WinClipboard.GetHistoryItemsAsync();
            if (result.Status != ClipboardHistoryItemsResultStatus.Success)
            {
                HistoryStatus.Text = LocalizationManager.Format("HistoryFailed", result.Status);
                return;
            }

            if (fullReload) unsupportedHistoryIds.Clear();
            var existing = fullReload ? new Dictionary<string, HistoryEntry>() : historyEntries.ToDictionary(entry => entry.Item.Id);
            var currentIds = new HashSet<string>();
            var entries = new List<HistoryEntry>();
            foreach (var item in result.Items)
            {
                currentIds.Add(item.Id);
                if (existing.TryGetValue(item.Id, out var cached))
                {
                    cached.Item = item;
                    entries.Add(cached);
                    continue;
                }
                if (unsupportedHistoryIds.Contains(item.Id)) continue;

                try
                {
                    var text = await ReadTextAsync(item.Content);
                    var thumbnail = text is null ? await ReadThumbnailAsync(item.Content) : null;
                    if (text is null && thumbnail is null)
                    {
                        unsupportedHistoryIds.Add(item.Id);
                        continue;
                    }
                    entries.Add(new HistoryEntry(item, text, thumbnail));
                }
                catch
                {
                    // One unavailable history item must not prevent the other entries from loading; it is retried next time.
                }
            }
            unsupportedHistoryIds.IntersectWith(currentIds);
            SyncHistoryEntries(entries);
            HistoryStatus.Text = LocalizationManager.Format("HistoryCount", historyEntries.Count);
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = LocalizationManager.Format("HistoryError", ex.Message);
        }
    }

    // Applies only insertions, moves, and removals so the selection and scroll position stay in place.
    private void SyncHistoryEntries(IReadOnlyList<HistoryEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (i < historyEntries.Count && ReferenceEquals(historyEntries[i], entries[i])) continue;
            var currentIndex = historyEntries.IndexOf(entries[i]);
            if (currentIndex >= 0) historyEntries.Move(currentIndex, i);
            else historyEntries.Insert(i, entries[i]);
        }
        while (historyEntries.Count > entries.Count) historyEntries.RemoveAt(historyEntries.Count - 1);
    }

    private static async Task<string?> ReadTextAsync(DataPackageView content)
    {
        if (content.Contains(StandardDataFormats.Rtf))
        {
            try { return PlainTextConverter.FromRtf(await content.GetRtfAsync()); }
            catch { /* Try another advertised text format. */ }
        }
        if (content.Contains(StandardDataFormats.Html))
        {
            try { return PlainTextConverter.FromHtml(await content.GetHtmlFormatAsync()); }
            catch { /* Try the plain text representation. */ }
        }
        if (content.Contains(StandardDataFormats.Text))
            return await content.GetTextAsync();
        return null;
    }

    private static async Task<BitmapSource?> ReadThumbnailAsync(DataPackageView content)
    {
        if (!content.Contains(StandardDataFormats.Bitmap)) return null;
        try
        {
            var reference = await content.GetBitmapAsync();
            using var winRtStream = await reference.OpenReadAsync();
            using var stream = winRtStream.AsStreamForRead();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelHeight = 240;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            // An undecodable image is treated the same as an unsupported history item.
            return null;
        }
    }

    private async void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryEntry { Text: { } text } entry) return;
        TextEditor.Text = text;
        EditStatus.Text = LocalizationManager.Format("LoadedHistory", entry.Timestamp.LocalDateTime.ToString("G"));
        await Task.CompletedTask;
    }

    private void HistoryItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem item || item.DataContext is not HistoryEntry entry) return;
        ShowHistoryMenu(entry, item);
        e.Handled = true;
    }

    private void HistoryMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HistoryEntry entry } button) return;
        ShowHistoryMenu(entry, button);
        e.Handled = true;
    }

    private void ShowHistoryMenu(HistoryEntry entry, UIElement placementTarget)
    {
        HistoryList.SelectedItem = entry;
        var contextMenu = new ContextMenu();
        if (entry.HasFormatting)
        {
            AddPasteMenuItem(contextMenu, entry, "PasteFormatted", keepFormatting: true);
            AddPasteMenuItem(contextMenu, entry, "PastePlain", keepFormatting: false);
        }
        else
        {
            AddPasteMenuItem(contextMenu, entry, "Paste", keepFormatting: true);
        }
        contextMenu.Items.Add(new Separator());

        var editItem = new MenuItem { Header = LocalizationManager.T("TextEditing"), IsEnabled = entry.Text is not null };
        editItem.Click += (_, _) =>
        {
            if (entry.Text is not { } text) return;
            TextEditor.Text = text;
            EditStatus.Text = LocalizationManager.Format("LoadedHistory", entry.Timestamp.LocalDateTime.ToString("G"));
            MainTabs.SelectedItem = TextEditingTab;
            TextEditor.Focus();
        };
        contextMenu.Items.Add(editItem);
        var translateItem = new MenuItem { Header = LocalizationManager.T("Translation"), IsEnabled = entry.Text is not null };
        translateItem.Click += (_, _) =>
        {
            if (entry.Text is not { } text) return;
            TranslationSource.Text = text;
            TranslationResult.Clear();
            TranslationStatus.Text = LocalizationManager.T("TranslationLoaded");
            MainTabs.SelectedItem = TranslationTab;
            TranslationSource.Focus();
        };
        contextMenu.Items.Add(translateItem);
        var deleteItem = new MenuItem { Header = LocalizationManager.T("Delete") };
        deleteItem.Click += async (_, _) => await DeleteHistoryEntryAsync(entry);
        contextMenu.Items.Add(deleteItem);
        contextMenu.Items.Add(new Separator());

        var savedMacros = settingsStore.LoadMacros();
        if (entry.Text is not { } text)
        {
            contextMenu.Items.Add(new MenuItem { Header = LocalizationManager.T("MacroTextOnly"), IsEnabled = false });
        }
        else if (savedMacros.Count == 0)
        {
            contextMenu.Items.Add(new MenuItem { Header = LocalizationManager.T("NoMacros"), IsEnabled = false });
        }
        else
        {
            foreach (var macro in savedMacros)
            {
                var menuItem = new MenuItem { Header = macro.Name };
                menuItem.Click += async (_, _) => await ApplyMacroToHistoryAsync(text, macro);
                contextMenu.Items.Add(menuItem);
            }
        }

        openHistoryMenu = contextMenu;
        contextMenu.Closed += (_, _) =>
        {
            if (ReferenceEquals(openHistoryMenu, contextMenu)) openHistoryMenu = null;
            if (historyRefreshPending) ScheduleHistoryRefresh();
        };
        contextMenu.PlacementTarget = placementTarget;
        contextMenu.Placement = placementTarget is ListBoxItem ? PlacementMode.MousePoint : PlacementMode.Bottom;
        contextMenu.IsOpen = true;
    }

    private void AddPasteMenuItem(ContextMenu contextMenu, HistoryEntry entry, string headerKey, bool keepFormatting)
    {
        var menuItem = new MenuItem { Header = LocalizationManager.T(headerKey) };
        menuItem.Click += async (_, _) => await PasteHistoryAsync(entry, keepFormatting);
        contextMenu.Items.Add(menuItem);
    }

    private async Task PasteHistoryAsync(HistoryEntry entry, bool keepFormatting)
    {
        try
        {
            var data = await PasteService.CreatePackageAsync(entry.Item.Content, entry.Text, keepFormatting);
            PasteService.SetClipboardWithoutHistory(data);
            if (!PasteService.IsAvailableTarget(pasteTargetWindow))
            {
                HistoryStatus.Text = LocalizationManager.T("PasteNoTarget");
                return;
            }

            HideToTray();
            if (!await PasteService.PasteToWindowAsync(pasteTargetWindow))
                ReportClipboardNormalizerStatus(LocalizationManager.T("PasteSendFailed"));
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = LocalizationManager.Format("PasteError", ex.Message);
        }
    }

    private async Task ApplyMacroToHistoryAsync(string text, TextMacro macro)
    {
        try
        {
            var transformedText = transforms.ApplyMacro(text, macro);
            var data = new DataPackage();
            data.SetText(transformedText);
            WinClipboard.SetContent(data);
            WinClipboard.Flush();
            HistoryStatus.Text = LocalizationManager.Format("MacroApplied", macro.Name);
            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = LocalizationManager.Format("MacroApplyError", macro.Name, ex.Message);
        }
    }

    private void LoadSelectedHistory_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryEntry { Text: { } text }) TextEditor.Text = text;
        else EditStatus.Text = LocalizationManager.T("SelectHistory");
    }

    private void PlainText_Click(object sender, RoutedEventArgs e)
    {
        TextEditor.Text = PlainTextConverter.FromText(TextEditor.Text);
        EditStatus.Text = LocalizationManager.T("PlainConverted");
    }

    private void Newline_Click(object sender, RoutedEventArgs e)
    {
        var mode = (NewlineMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "CRLF";
        TextEditor.Text = TextTransformService.NormalizeNewlines(TextEditor.Text, mode);
        EditStatus.Text = LocalizationManager.Format("NewlinesConverted", mode);
    }

    private void CollapseBlankLines_Click(object sender, RoutedEventArgs e)
    {
        TextEditor.Text = TextTransformService.CollapseBlankLines(TextEditor.Text);
        EditStatus.Text = LocalizationManager.T("BlankLinesCollapsed");
    }

    private void Replace_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var operation = CreateReplaceOperation();
            TextEditor.Text = transforms.Apply(TextEditor.Text, operation);
            EditStatus.Text = LocalizationManager.T(RegexMode.IsChecked == true ? "RegexReplaced" : "TextReplaced");
        }
        catch (RegexMatchTimeoutException)
        {
            EditStatus.Text = LocalizationManager.T("RegexTimeout");
        }
        catch (ArgumentException ex)
        {
            EditStatus.Text = LocalizationManager.Format("RegexInvalid", ex.Message);
        }
    }

    private TextOperation CreateReplaceOperation() => new()
    {
        Kind = TextOperationKind.ReplaceText,
        Value = FindText.Text,
        Replacement = ReplacementText.Text,
        UseRegularExpression = RegexMode.IsChecked == true,
        IgnoreCase = IgnoreCase.IsChecked == true,
        Multiline = RegexMultiline.IsChecked == true
    };

    private async void CopyResult_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var before = TextEditor.Text;
            var data = new DataPackage();
            data.SetText(before);
            WinClipboard.SetContent(data);
            WinClipboard.Flush();
            EditStatus.Text = LocalizationManager.T("ClipboardCopied");
            await Task.Delay(250);
            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            EditStatus.Text = LocalizationManager.Format("ClipboardCopyError", ex.Message);
        }
    }

    private void NewMacro_Click(object sender, RoutedEventArgs e)
    {
        var macro = new TextMacro { Name = LocalizationManager.T("NewMacroName") };
        macros.Add(macro);
        MacroList.SelectedItem = macro;
        MarkMacroChangesPending();
        MacroName.Focus();
        MacroName.SelectAll();
        MacroStatus.Text = LocalizationManager.T("AddStepsPrompt");
    }

    private void MacroList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        selectedMacro = MacroList.SelectedItem as TextMacro;
        updatingMacroName = true;
        MacroName.Text = selectedMacro?.Name ?? "";
        updatingMacroName = false;
        MacroSteps.ItemsSource = selectedMacro?.Operations;
    }

    private void MacroName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingMacroName || selectedMacro is null) return;
        selectedMacro.Name = MacroName.Text;
        MacroList.Items.Refresh();
        MarkMacroChangesPending();
    }

    private void AddPlainStep_Click(object sender, RoutedEventArgs e) => AddOperation(new() { Kind = TextOperationKind.PlainText });
    private void AddNewlineStep_Click(object sender, RoutedEventArgs e)
    {
        var mode = (MacroNewlineMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "CRLF";
        AddOperation(new() { Kind = TextOperationKind.NormalizeNewlines, Value = mode });
    }
    private void AddBlankStep_Click(object sender, RoutedEventArgs e) => AddOperation(new() { Kind = TextOperationKind.CollapseBlankLines });
    private void AddReplaceStep_Click(object sender, RoutedEventArgs e) => AddOperation(CreateMacroReplaceOperation());

    private TextOperation CreateMacroReplaceOperation() => new()
    {
        Kind = TextOperationKind.ReplaceText,
        Value = MacroFindText.Text,
        Replacement = MacroReplacementText.Text,
        UseRegularExpression = MacroRegexMode.IsChecked == true,
        IgnoreCase = MacroIgnoreCase.IsChecked == true,
        Multiline = MacroRegexMultiline.IsChecked == true
    };

    private void MacroSteps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MacroSteps.SelectedItem is not TextOperation operation) return;
        MacroFindText.Text = operation.Kind == TextOperationKind.ReplaceText ? operation.Value : "";
        MacroReplacementText.Text = operation.Kind == TextOperationKind.ReplaceText ? operation.Replacement : "";
        MacroRegexMode.IsChecked = operation.UseRegularExpression;
        MacroIgnoreCase.IsChecked = operation.IgnoreCase;
        MacroRegexMultiline.IsChecked = operation.Multiline;
        if (operation.Kind == TextOperationKind.NormalizeNewlines)
            MacroNewlineMode.SelectedIndex = operation.Value switch { "LF" => 1, "CR" => 2, _ => 0 };
    }

    private void AddOperation(TextOperation operation)
    {
        if (selectedMacro is null)
        {
            MacroStatus.Text = LocalizationManager.T("CreateOrSelectMacro");
            return;
        }
        selectedMacro.Operations.Add(operation);
        MarkMacroChangesPending();
        MacroSteps.Items.Refresh();
        MacroSteps.SelectedIndex = selectedMacro.Operations.Count - 1;
        MacroStatus.Text = LocalizationManager.T("StepAdded");
    }

    private void UpdateStep_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMacro is null || MacroSteps.SelectedItem is not TextOperation operation) return;
        switch (operation.Kind)
        {
            case TextOperationKind.NormalizeNewlines:
                operation.Value = (MacroNewlineMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "CRLF";
                break;
            case TextOperationKind.ReplaceText:
                var replacement = CreateMacroReplaceOperation();
                operation.Value = replacement.Value;
                operation.Replacement = replacement.Replacement;
                operation.UseRegularExpression = replacement.UseRegularExpression;
                operation.IgnoreCase = replacement.IgnoreCase;
                operation.Multiline = replacement.Multiline;
                break;
        }
        MarkMacroChangesPending();
        MacroSteps.Items.Refresh();
        MacroStatus.Text = LocalizationManager.T("StepUpdated");
    }

    private void SaveMacro_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMacro is null) { MacroStatus.Text = LocalizationManager.T("SelectMacroToSave"); return; }
        if (string.IsNullOrWhiteSpace(MacroName.Text)) { MacroStatus.Text = LocalizationManager.T("MacroNameRequired"); return; }
        selectedMacro.Name = MacroName.Text.Trim();
        TrySaveMacros(showSuccess: true);
    }

    private bool TrySaveMacros(bool showSuccess)
    {
        if (macros.Any(macro => string.IsNullOrWhiteSpace(macro.Name)))
        {
            MacroStatus.Text = LocalizationManager.T("AllMacroNamesRequired");
            return false;
        }

        try
        {
            settingsStore.SaveMacros(macros);
            macroChangesPending = false;
            MacroList.Items.Refresh();
            if (showSuccess) MacroStatus.Text = LocalizationManager.Format("MacroSaved", selectedMacro?.Name ?? "");
            return true;
        }
        catch (Exception ex)
        {
            MacroStatus.Text = LocalizationManager.Format("MacroSaveError", ex.Message);
            if (!showSuccess)
            {
                MessageBox.Show(this, MacroStatus.Text, LocalizationManager.T("MacroSaveDialogTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return false;
        }
    }

    private void MarkMacroChangesPending()
    {
        macroChangesPending = true;
        MacroStatus.Text = LocalizationManager.T("MacroUnsaved");
    }

    private void DeleteMacro_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMacro is null) return;
        var removed = selectedMacro;
        var name = removed.Name;
        var index = macros.IndexOf(removed);
        macros.RemoveAt(index);
        try
        {
            settingsStore.SaveMacros(macros);
            macroChangesPending = false;
        }
        catch (Exception ex)
        {
            macros.Insert(index, removed);
            MacroList.SelectedItem = removed;
            selectedMacro = removed;
            MacroStatus.Text = LocalizationManager.Format("MacroDeleteError", ex.Message);
            return;
        }

        MacroStatus.Text = LocalizationManager.Format("MacroDeleted", name);
    }

    private void MoveStepUp_Click(object sender, RoutedEventArgs e) => MoveSelectedStep(-1);
    private void MoveStepDown_Click(object sender, RoutedEventArgs e) => MoveSelectedStep(1);

    private void MoveSelectedStep(int delta)
    {
        if (selectedMacro is null) return;
        var index = MacroSteps.SelectedIndex;
        var next = index + delta;
        if (index < 0 || next < 0 || next >= selectedMacro.Operations.Count) return;
        (selectedMacro.Operations[index], selectedMacro.Operations[next]) =
            (selectedMacro.Operations[next], selectedMacro.Operations[index]);
        MarkMacroChangesPending();
        MacroSteps.Items.Refresh();
        MacroSteps.SelectedIndex = next;
    }

    private void RemoveStep_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMacro is null || MacroSteps.SelectedItem is not TextOperation operation) return;
        selectedMacro.Operations.Remove(operation);
        MarkMacroChangesPending();
        MacroSteps.Items.Refresh();
    }

    private void RunMacro_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMacro is null) { MacroStatus.Text = LocalizationManager.T("SelectMacroToRun"); return; }
        try
        {
            TextEditor.Text = transforms.ApplyMacro(TextEditor.Text, selectedMacro);
            MacroStatus.Text = LocalizationManager.Format("MacroRan", selectedMacro.Name);
        }
        catch (Exception ex)
        {
            MacroStatus.Text = LocalizationManager.Format("MacroRunError", ex.Message);
        }
    }

    private async void Translate_Click(object sender, RoutedEventArgs e)
    {
        TranslationStatus.Text = LocalizationManager.T("TranslationWorking");
        try
        {
            var result = await translation.TranslateAsync(TranslationSource.Text,
                EndpointSetting.Text, ModelSetting.Text, SourceLanguageSetting.Text, TargetLanguageSetting.Text);
            TranslationResult.Text = result;
            TranslationStatus.Text = LocalizationManager.T("TranslationDone");
        }
        catch (Exception ex)
        {
            TranslationStatus.Text = LocalizationManager.Format("TranslationError", ex.Message);
        }
    }

    private void LoadSelectedTranslation_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryEntry { Text: { } text })
        {
            TranslationSource.Text = text;
            TranslationStatus.Text = LocalizationManager.T("TranslationLoaded");
        }
        else TranslationStatus.Text = LocalizationManager.T("SelectHistory");
    }

    private void UseTranslation_Click(object sender, RoutedEventArgs e)
    {
        TextEditor.Text = TranslationResult.Text;
        EditStatus.Text = LocalizationManager.T("TranslationToEditor");
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var nextSettings = new AppSettings
        {
            OllamaEndpoint = EndpointSetting.Text.Trim(),
            OllamaModel = ModelSetting.Text.Trim(),
            SourceLanguage = SourceLanguageSetting.Text.Trim(),
            TargetLanguage = TargetLanguageSetting.Text.Trim(),
            Theme = (ThemeSetting.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System",
            UiLanguage = (LanguageSetting.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System",
            ActivationHotkey = HotkeySetting.Text.Trim(),
            WindowPlacement = (DisplayPositionSetting.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Caret",
            NormalizeClipboardNewlines = NormalizeClipboardNewlinesSetting.IsChecked == true
        };
        try
        {
            var hotkey = HotkeySetting.Text.Trim();
            var shortcutStatus = LocalizationManager.T("SettingsSaved");
            if (Application.Current is App app && !app.ConfigureGlobalHotkey(hotkey, out shortcutStatus))
            {
                FooterStatus.Text = shortcutStatus;
                return;
            }
            settingsStore.SaveSettings(nextSettings);
            startupRegistration.SetEnabled(AutoStartSetting.IsChecked == true);
            settings = nextSettings;
            ThemeManager.Apply(settings.Theme);
            LocalizationManager.Apply(settings.UiLanguage);
            MacroSteps.Items.Refresh();
            if (Application.Current is App currentApp) currentApp.RefreshTrayLocalization();
            FooterStatus.Text = hotkey.Length == 0 ? LocalizationManager.T("SettingsSaved") : shortcutStatus;
        }
        catch (Exception ex)
        {
            if (Application.Current is App app)
                app.ConfigureGlobalHotkey(settings.ActivationHotkey, out _);
            FooterStatus.Text = LocalizationManager.Format("SettingsSaveError", ex.Message);
        }
    }

    private void PopulateSettingsControls()
    {
        EndpointSetting.Text = settings.OllamaEndpoint;
        ModelSetting.Text = settings.OllamaModel;
        SourceLanguageSetting.Text = settings.SourceLanguage == "自動判定" ? LocalizationManager.T("SourceAuto") : settings.SourceLanguage;
        TargetLanguageSetting.Text = settings.TargetLanguage;
        AutoStartSetting.IsChecked = startupRegistration.IsEnabled();
        NormalizeClipboardNewlinesSetting.IsChecked = settings.NormalizeClipboardNewlines;
        HotkeySetting.Text = settings.ActivationHotkey;
        DisplayPositionSetting.SelectedIndex = settings.WindowPlacement == "Mouse" ? 1 : 0;
        ThemeSetting.SelectedIndex = settings.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        LanguageSetting.SelectedIndex = settings.UiLanguage switch { "English" => 1, "Japanese" => 2, _ => 0 };
    }

    private void HotkeySetting_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.None)
        {
            FooterStatus.Text = LocalizationManager.T("HotkeyModifierRequired");
            return;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        HotkeySetting.Text = string.Join('+', parts);
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e) => HotkeySetting.Clear();

    private sealed class HistoryEntry(ClipboardHistoryItem item, string? text, BitmapSource? thumbnail)
    {
        public ClipboardHistoryItem Item { get; set; } = item;
        public string? Text { get; } = text;
        public BitmapSource? Thumbnail { get; } = thumbnail;
        public DateTimeOffset Timestamp => Item.Timestamp;
        public string? PreviewText { get; } = text is null ? null : MakePreview(text);
        public bool HasFormatting { get; } =
            item.Content.Contains(StandardDataFormats.Rtf) || item.Content.Contains(StandardDataFormats.Html);

        private static string MakePreview(string value)
        {
            // Keep line breaks so the card can show up to three lines; the view trims the rest.
            var preview = value.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ').Trim();
            return preview.Length > 600 ? preview[..600] : preview;
        }
    }
}
