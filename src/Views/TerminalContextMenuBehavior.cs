using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Iciclecreek.Terminal;
using TermThing.Configuration;
using TermThing.Sessions;

namespace TermThing.Views;

/// <summary>
/// Attaches mouse and paste-flow behaviours to a <see cref="TerminalControl"/>:
///
/// • RightClick / MiddleClick        → paste (with confirmation dialog by default), per
///                                     <see cref="AppSettings.MousePasteButton"/>. A plain
///                                     right-click that doesn't paste opens the menu.
/// • Ctrl+RightClick                 → context menu (Copy / Paste / Clear Scrollback).
/// • Ctrl+MouseWheel                 → adjust font size, persist to TempSettings.
/// • Ctrl+Shift+V (Cmd+V on macOS)   → sanitized paste, no confirmation.
///
/// The paste flow consults <see cref="AppSettings.SkipPasteConfirmation"/> (global)
/// and <see cref="SessionSettings.SkipPasteConfirmation"/> (per-session) and only
/// pops the <see cref="PasteConfirmDialog"/> when neither is set.
///
/// Future ideas to layer in here:
///   - Word-boundary double-click configuration (currently hard-coded in XTerm).
///   - "Copy as HTML" with ANSI colour preservation.
///   - In-terminal search (Ctrl+F) using XTerm's search API.
///   - Hyperlink detection (OSC 8 or regex-based) with Ctrl+Click.
///   - Configurable scroll lines per wheel notch.
/// </summary>
public static class TerminalContextMenuBehavior
{
    private const double MinFontSize = 6;
    private const double MaxFontSize = 36;

    /// <summary>How clipboard text is rewritten before it reaches the PTY. See <see cref="PasteSanitizer"/>.</summary>
    private const PasteSanitizationMode PasteSanitization = PasteSanitizationMode.AsciiPunctuation;

    private static readonly Dictionary<TerminalControl, AttachContext> _contexts = new();

    // Kept apart from _contexts, which is dropped when a terminal leaves the tree (float/dock).
    private static readonly ConditionalWeakTable<TerminalControl, Func<string, bool>> _pasteHandlers = new();

    private sealed class AttachContext
    {
        public SessionDefinition? Definition;
        public Action? SaveConfig;
    }

    /// <summary>
    /// Attaches all mouse behaviours to <paramref name="tc"/>. Call once after the
    /// <see cref="TerminalControl"/> is constructed. Pass <paramref name="definition"/>
    /// and <paramref name="saveConfig"/> so the per-session paste-skip flag can be
    /// read and persisted from the paste confirmation dialog.
    /// </summary>
    public static void Attach(TerminalControl tc, SessionDefinition? definition = null, Action? saveConfig = null)
    {
        _contexts[tc] = new AttachContext { Definition = definition, SaveConfig = saveConfig };
        tc.DetachedFromVisualTree += (_, _) => _contexts.Remove(tc);

        // Show the standard text-selection (I-beam) cursor over the terminal so
        // it's obvious that text in here is selectable. The cursor automatically
        // reverts to the parent's default when the pointer leaves the control.
        tc.Cursor = new Cursor(StandardCursorType.Ibeam);

        // Tunneling handlers fire before the TerminalView's own bubbling handlers,
        // giving us the chance to handle (and optionally suppress) events first.
        tc.AddHandler(InputElement.PointerPressedEvent,      OnPointerPressed, RoutingStrategies.Tunnel);
        tc.AddHandler(InputElement.PointerWheelChangedEvent, OnPointerWheel,   RoutingStrategies.Tunnel);
        tc.AddHandler(InputElement.KeyDownEvent,             OnKeyDown,        RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Hands pastes into <paramref name="tc"/> (already sanitized and confirmed) to
    /// <paramref name="handler"/> instead of the emulator, e.g. a tmux pane, where tmux
    /// knows better whether to bracket them. The handler returns false to decline, and
    /// the emulator pastes as usual. Null removes it.
    /// </summary>
    public static void SetPasteHandler(TerminalControl tc, Func<string, bool>? handler)
    {
        if (handler is null) _pasteHandlers.Remove(tc);
        else _pasteHandlers.AddOrUpdate(tc, handler);
    }

    // -----------------------------------------------------------------------
    // Keyboard paste — claimed here so it is sanitized like every other paste
    // -----------------------------------------------------------------------

    private static async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TerminalControl tc || e.Key != Key.V) return;

        bool isPasteChord = e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)
                            || (OperatingSystem.IsMacOS() && e.KeyModifiers == KeyModifiers.Meta);
        if (!isPasteChord) return;

        // The terminal library would paste the raw clipboard for these chords.
        e.Handled = true;

        var text = await ReadSanitizedClipboardAsync(tc);
        if (!string.IsNullOrEmpty(text))
            await SendPasteAsync(tc, text, execute: false);
    }

    // -----------------------------------------------------------------------
    // Right-click → paste-with-confirm, or copy if selection, or menu if Ctrl
    // -----------------------------------------------------------------------

    private static async void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TerminalControl tc) return;

        var props = e.GetCurrentPoint(tc).Properties;
        var pasteButton = SettingsService.App.MousePasteButton;
        bool right  = props.IsRightButtonPressed;
        // Middle-click is only ours when it pastes; otherwise it goes on to the terminal
        // library (which reports it to mouse-tracking apps) untouched.
        bool middle = props.IsMiddleButtonPressed && pasteButton != MousePasteButton.Right;
        if (!right && !middle) return;

        // Always claim the event — we replace the terminal library's default behaviour.
        e.Handled = true;

        var view  = GetTerminalView(tc);
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (right && (ctrl || pasteButton == MousePasteButton.Middle))
        {
            // Ctrl+RightClick (or any right-click when middle-click is the paste button)
            // → show the explicit Copy/Paste/Clear menu.
            BuildContextMenu(tc).Open(tc);
            return;
        }

        // The paste button → always paste (gated by confirmation settings).
        // Copy lives on the explicit context menu so a stray single-cell selection
        // can never silently swallow a paste action.
        if (view != null)
            await RequestPasteAsync(tc, view);
    }

    private static ContextMenu BuildContextMenu(TerminalControl tc)
    {
        var view     = GetTerminalView(tc);
        var terminal = tc.Terminal;
        bool hasSelection = terminal.Selection.HasSelection;

        var copyItem = new MenuItem { Header = "Copy", IsEnabled = hasSelection };
        copyItem.Click += async (_, _) =>
        {
            if (view != null) await CopyWithFeedbackAsync(tc, view);
        };

        var pasteItem = new MenuItem { Header = "Paste" };
        pasteItem.Click += async (_, _) =>
        {
            if (view != null) await RequestPasteAsync(tc, view);
        };

        // Clear Scrollback — investigate whether XTerm.Terminal exposes this API.
        // TODO: if a ClearScrollback() method is added to TerminalView/Terminal in
        //       the Iciclecreek.Avalonia.TerminalWindow library, wire it up here.
        var clearItem = new MenuItem
        {
            Header    = "Clear Scrollback",
            IsEnabled = false,
        };

        return new ContextMenu
        {
            Items = { copyItem, pasteItem, new Separator(), clearItem },
        };
    }

    // -----------------------------------------------------------------------
    // Copy with visual feedback (clear selection + toast)
    // -----------------------------------------------------------------------

    private static async Task CopyWithFeedbackAsync(TerminalControl tc, TerminalView view)
    {
        var copied = await view.CopyAsync();
        if (!copied) return;
        tc.Terminal.Selection.ClearSelection();
        Toast.Show(tc, "Copied");
    }

    // -----------------------------------------------------------------------
    // Paste flow with confirmation
    // -----------------------------------------------------------------------

    private static async Task RequestPasteAsync(TerminalControl tc, TerminalView view)
    {
        var top = TopLevel.GetTopLevel(tc);

        // Confirm against what will actually be sent, not what is on the clipboard —
        // and send exactly that text, rather than re-reading a clipboard that may have
        // changed while the dialog was open. Previewing the raw text would also let the
        // newline guard below miss a Unicode line separator that sanitizing turns into
        // a real newline.
        var text = await ReadSanitizedClipboardAsync(tc);
        if (string.IsNullOrEmpty(text)) return;

        _contexts.TryGetValue(tc, out var ctx);
        var def = ctx?.Definition;

        var owner = top as Window;

        // -----------------------------------------------------------------
        // Newline guard — separate, stronger gate. Runs BEFORE the regular
        // paste-confirm so a user who silenced the regular dialog still gets
        // warned when the clipboard would execute a multi-line command.
        // -----------------------------------------------------------------
        bool containsNewline = text.IndexOfAny(new[] { '\n', '\r' }) >= 0;
        if (containsNewline)
        {
            bool skipNewlineGlobal  = SettingsService.App.SkipNewlinePasteConfirmation;
            bool skipNewlineSession = def?.Settings?.SkipNewlinePasteConfirmation == true;

            if (!skipNewlineGlobal && !skipNewlineSession)
            {
                if (owner == null) return;  // no host → fail closed for the dangerous case
                var nlDialog = new NewlinePasteConfirmDialog(text);
                var nlResult = await nlDialog.ShowDialog<NewlinePasteConfirmResult?>(owner);
                if (nlResult == null) return;  // user cancelled

                if (nlResult.SkipGlobally)
                {
                    SettingsService.App.SkipNewlinePasteConfirmation = true;
                    SettingsService.SaveApp();
                }
                if (nlResult.SkipForSession && def != null && ctx?.SaveConfig != null)
                {
                    def.Settings = def.EnsureSettings() with { SkipNewlinePasteConfirmation = true };
                    ctx.SaveConfig();
                }
            }

            // Newline approval covers the regular paste warning too — skip
            // it so the user doesn't see two dialogs back-to-back for one paste.
            // Ensure a trailing Enter so the final line actually runs — this is the
            // "Paste and execute" action, so it must execute.
            await SendPasteAsync(tc, text, execute: true);
            return;
        }

        // -----------------------------------------------------------------
        // Regular (single-line) paste path — existing flow.
        // -----------------------------------------------------------------
        bool skipGlobal  = SettingsService.App.SkipPasteConfirmation;
        bool skipSession = def?.Settings?.SkipPasteConfirmation == true;

        if (skipGlobal || skipSession)
        {
            await SendPasteAsync(tc, text, execute: false);
            return;
        }

        if (owner == null)
        {
            // No window host → fall through to direct paste rather than silently dropping.
            await SendPasteAsync(tc, text, execute: false);
            return;
        }

        var dialog = new PasteConfirmDialog(text);
        var result = await dialog.ShowDialog<PasteConfirmResult?>(owner);
        if (result == null) return;

        if (result.SkipGlobally)
        {
            SettingsService.App.SkipPasteConfirmation = true;
            SettingsService.SaveApp();
        }

        if (result.SkipForSession && def != null && ctx?.SaveConfig != null)
        {
            // SessionSettings is a record — mutate via `with` then reassign.
            // EnsureSettings creates a record when the definition had none, so the
            // "remember for this session" choice isn't silently dropped.
            def.Settings = def.EnsureSettings() with { SkipPasteConfirmation = true };
            ctx.SaveConfig();
        }

        await SendPasteAsync(tc, text, execute: false);
    }

    private static async Task<string?> ReadSanitizedClipboardAsync(TerminalControl tc)
    {
        var clipboard = TopLevel.GetTopLevel(tc)?.Clipboard;
        if (clipboard == null) return null;

        var transfer = await clipboard.TryGetDataAsync();
        if (transfer == null) return null;
        var rawText = await transfer.TryGetTextAsync();

        return PasteSanitizer.Sanitize(rawText, PasteSanitization);
    }

    /// <summary>
    /// Sends already-sanitized text through the emulator's paste entry point, which
    /// applies bracketed paste (mode 2004) or paste announcement (mode 5522) as the
    /// application asked for.
    /// </summary>
    private static async Task SendPasteAsync(TerminalControl tc, string text, bool execute)
    {
        var terminal = tc.Terminal;

        // For the "execute" case the executing Enter is sent separately, after the
        // bracketed-paste terminator; a newline inside the bracket is literal.
        if (execute)
            text = text.TrimEnd('\n');

        if (_pasteHandlers.TryGetValue(tc, out var handler) && handler(text))
        {
            if (execute) await tc.SendInputAsync("\r");
            return;
        }

        terminal.Paste(text);

        // An announced paste (5522) is fetched by the application later, so an Enter
        // sent now would run the line before the paste lands. Leave it unexecuted.
        if (execute && !terminal.PasteNotificationMode)
            await tc.SendInputAsync("\r");
    }

    private static TerminalView? GetTerminalView(TerminalControl tc)
        => tc.GetVisualDescendants()
             .OfType<TerminalView>()
             .FirstOrDefault();

    // -----------------------------------------------------------------------
    // Ctrl+Wheel → font size
    // -----------------------------------------------------------------------

    private static void OnPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not TerminalControl tc) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

        // On the control, not its TerminalView: the view follows it through its template,
        // and owners can watch it (tmux control mode keeps a tab's panes at one size).
        var delta   = e.Delta.Y > 0 ? 1.0 : -1.0;
        var newSize = Math.Clamp(tc.FontSize + delta, MinFontSize, MaxFontSize);
        tc.FontSize = newSize;

        SettingsService.Temp.TerminalFontSize = newSize;
        SettingsService.SaveTemp();

        e.Handled = true;
    }
}
