# Native keyboard menu UX: local validation plan

Branch: `feature/native-keyboard-menu-ux`. Base: `a8c77b50fe249cd6cfccdaf4d9072a6a3601b738`.

This branch is a candidate implementation, **not** a verified Unity build. Keep `master` untouched. Test the existing commits without editing source; report failures with reproductions before proposing fixes.

## Setup

1. Record the feature branch HEAD and working-tree status. Check out this exact branch without discarding any existing local changes.
2. Inspect the installed Unity Editor and available tooling. `ProjectSettings/ProjectVersion.txt` specifies Unity `6000.3.5f2`; `Packages/manifest.json` specifies Unity Input System `1.17.0`. Verify installed versions and dependency compatibility instead of assuming they are available.
3. Initialize `YARG.Core` submodule using the repository's normal workflow. Avoid changing submodule pointers.
4. Use the user's NixOS/Hyprland/Wayland environment as-is. Do not introduce global package installations, unrequested FHS compatibility environments, or privileged configuration changes. Report setup blockers.
5. Open the project in Unity, capture compilation diagnostics, run available tests and launch the game. If a compile/test command is unavailable, report that precisely.

## Acceptance matrix

- **Native keyboard navigation:** Without any player, arrow keys navigate, Tab/Shift+Tab traverse selection, Enter activates exactly once on press, Escape backs out, Space activates selected controls. Hold Enter: one activation; hold directional key: responsive repeat. No guitar-fret menu actions from numeric keys.
- **Keyboard player:** With keyboard assigned as a gameplay instrument, menu controls behave the same as without a player. Keyboard gameplay key bindings remain unchanged when launching a song.
- **Pause menus:** During gameplay, Escape pauses/resumes exactly once, without also executing Back. While paused, arrows, Tab, Enter and Space operate the pause menu, including quick settings and practice/section views. Inputs must never navigate while gameplay is unpaused.
- **Controllers:** Guitar/gamepad/drum navigation remains functional, including button holds and directional repeats. When keyboard and controller are both present, input is not duplicated or lost. Test controller navigation while a search field is focused.
- **Library type-to-search:** From list selection, type a letter, number, punctuation, and a word. First character appears once, search filters immediately, and a result is selected. Rapid typing followed by Enter activates current highlighted result, not a stale result. Enter with a nonempty setlist executes the existing primary action rather than silently changing setlist semantics.
- **Search editing:** Search with a keyboard layout other than US, accented characters, IME composition, Backspace/Delete, caret movement with Left/Right, spaces, Ctrl+F, Ctrl+A/C/X/V, Ctrl+V from outside the field, and long pasted strings. Record unsupported behavior as a defect, not a pass.
- **Escape:** First press with a query clears search, second press navigates back. Existing filtered search (including attribute filters) clears correctly. Clear must not restore text via TMP's default Escape behavior. Verify pre-search selection restores if still available.
- **Library movement:** Up/Down move through filtered results; PageUp/Down navigate ten rows, Home/End go to list ends when not editing, Alt+Up/Down jump between sections. Arrow Left/Right edit caret while search is active, rather than triggering section actions.
- **Settings:** Type-to-search functions on tabs with a visible search field. Ctrl+F focuses and selects the query. Enter while the 250 ms settings-result populator is working must do nothing rather than activate a stale setting. Enter afterward selects the highlighted setting. Clearing search restores categories.
- **Modal safety:** Open popup, rename field, confirmation dialog, keyboard binding capture, settings overlay and filters overlay. Typing must never modify a search field behind an overlay. Escape cannot clear background search and simultaneously close an overlay. Binding capture must receive the intended key without accidentally triggering a menu action.
- **Focus:** Move between keyboard, mouse, controller, input field, menus and gameplay. Search focus must not persist behind overlays. Text fields other than search must keep standard editing behavior.
- **Contextual help:** Use keyboard and controller alternately. Check that matching shortcuts/icons update without flicker, incorrect key labels, or missing controller-specific actions. Verify help buttons remain clickable.
- **Persistence:** Restart game; old `bindings.json` should still load, with gameplay bindings retained. No destructive profile migration, settings corruption, or unexpected controller rebinds.
- **Runtime:** Check Windows/Proton where available and native Linux/Wayland if supported by the local build. Test keyboard layout changes and alt-tab/focus loss. No stuck holds, unintended search, or repeat after returning to focus.

## Reporting contract

Deliver exact Unity version, platform, source commit, whether compilation succeeded, available automated test results, manual test matrix (pass/fail/not tested), each defect's exact reproduction steps, expected and actual behavior, relevant log excerpts, and screenshots/video only if they help. Distinguish failures caused by missing local tools from source failures. Do not modify or commit fixes during this testing-only task.

## Known verification risks

- Unity itself has not compiled these commits in the authoring environment.
- TMP focus and Input System event ordering must be checked on device; first-character duplication and IME composition require explicit testing.
- Help-bar keyboard hints currently cover standard navigation actions, not every instrument-specific action.
- Existing serialized keyboard menu mappings remain stored for compatibility but are ignored by menu dispatch.
