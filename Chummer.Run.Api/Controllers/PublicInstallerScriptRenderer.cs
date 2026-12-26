using System.Text;

namespace Chummer.Run.Api.Controllers;

// Renders already-authorized installer inputs; request, ticket and release policy stay with the caller.
internal static class PublicInstallerScriptRenderer
{
    internal static string RenderMacInstallBootstrapScript(
        IReadOnlyList<MacInstallBootstrapArtifact> artifacts,
        string publicBaseUrl,
        string accountUrl,
        string downloadsUrl,
        string helpUrl)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        if (artifacts.Count == 0)
        {
            throw new ArgumentException("at least one Mac bootstrap artifact is required.", nameof(artifacts));
        }

        StringBuilder builder = new();
        builder.AppendLine("#!/usr/bin/env bash");
        builder.AppendLine("set -euo pipefail");
        builder.AppendLine();
        builder.Append("PUBLIC_BASE_URL='").Append(SingleQuoteShellLiteral(publicBaseUrl)).AppendLine("'");
        builder.Append("ACCOUNT_URL='").Append(SingleQuoteShellLiteral(accountUrl)).AppendLine("'");
        builder.Append("DOWNLOADS_URL='").Append(SingleQuoteShellLiteral(downloadsUrl)).AppendLine("'");
        builder.Append("HELP_URL='").Append(SingleQuoteShellLiteral(helpUrl)).AppendLine("'");
        builder.AppendLine("APP_CHOICES=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.ShortLabel)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("ARTIFACT_TITLES=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.Title)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("DOWNLOAD_URLS=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.DownloadUrl)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("CLAIM_CODES=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.ClaimCode)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("HEAD_IDS=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.HeadId)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("SHA256_DIGESTS=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.Sha256 ?? string.Empty)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("DMG_NAMES=(");
        foreach (var artifact in artifacts)
        {
            string fallbackName = string.IsNullOrWhiteSpace(artifact.DmgName) ? "chummer-macos-preview.dmg" : artifact.DmgName;
            builder.Append("  '").Append(SingleQuoteShellLiteral(fallbackName)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("ARTIFACT_ARCHES=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(SingleQuoteShellLiteral(artifact.Architecture ?? string.Empty)).AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("LAUNCH_AFTER_INSTALL=(");
        foreach (var artifact in artifacts)
        {
            builder.Append("  '").Append(artifact.LaunchAfterInstall ? "1" : "0").AppendLine("'");
        }
        builder.AppendLine(")");
        builder.AppendLine("DOWNLOAD_DIR=\"$HOME/Downloads\"");
        builder.AppendLine("WORK_ROOT=\"${TMPDIR:-/tmp}/chummer-install-${RANDOM}\"");
        builder.AppendLine("TARGET_ROOT=\"/Applications\"");
        builder.AppendLine("GUI_ENABLED=0");
        builder.AppendLine("OPEN_SELECTED_AFTER_INSTALL=1");
        builder.AppendLine("INSTALL_SCOPE_DESCRIPTION=\"/Applications\"");
        builder.AppendLine("SHORTCUT_MODE=\"applications\"");
        builder.AppendLine("SHORTCUT_DESCRIPTION=\"Applications only\"");
        builder.AppendLine("declare -a SELECTED_INDEXES=()");
        builder.AppendLine("declare -a DEFAULT_SELECTED_INDEXES=()");
        builder.AppendLine("declare -a DEFAULT_APP_CHOICES=()");
        builder.AppendLine("declare -a INSTALL_WARNINGS=()");
        builder.AppendLine("LINKED_CONFIRMED_COUNT=0");
        builder.AppendLine("TOTAL_STEPS=1");
        builder.AppendLine("CURRENT_STEP=0");
        builder.AppendLine();
        builder.AppendLine("supports_gui() {");
        builder.AppendLine("  command -v osascript >/dev/null 2>&1 && [[ -z \"${CI:-}\" ]]");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("notify_gui() {");
        builder.AppendLine("  local title=\"$1\"");
        builder.AppendLine("  local message=\"$2\"");
        builder.AppendLine("  if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("    osascript - \"$title\" \"$message\" <<'APPLESCRIPT' >/dev/null 2>&1 || true");
        builder.AppendLine("on run argv");
        builder.AppendLine("  display notification (item 2 of argv) with title (item 1 of argv)");
        builder.AppendLine("end run");
        builder.AppendLine("APPLESCRIPT");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("run_gui_dialog() {");
        builder.AppendLine("  local script_name=\"$1\"");
        builder.AppendLine("  shift");
        builder.AppendLine("  osascript - \"$script_name\" \"$@\" <<'APPLESCRIPT'");
        builder.AppendLine("on run argv");
        builder.AppendLine("  set commandName to item 1 of argv");
        builder.AppendLine("  set payload to {}");
        builder.AppendLine("  if (count of argv) > 1 then");
        builder.AppendLine("    set payload to items 2 thru -1 of argv");
        builder.AppendLine("  end if");
        builder.AppendLine("  if commandName is \"welcome\" then");
        builder.AppendLine("    display dialog \"Chummer Setup will guide you through installing the current Mac desktop builds, linking them to this account, and optionally opening them when finished.\" with title \"Chummer Setup\" buttons {\"Cancel\", \"Continue\"} default button \"Continue\" with icon note");
        builder.AppendLine("    return \"continue\"");
        builder.AppendLine("  else if commandName is \"select-app-mode\" then");
        builder.AppendLine("    set hostLabel to item 1 of payload");
        builder.AppendLine("    set defaultSummary to item 2 of payload");
        builder.AppendLine("    set promptText to \"Auto select the matching \" & hostLabel & \" builds for this Mac, or choose manually?\"");
        builder.AppendLine("    if defaultSummary is not \"\" then");
        builder.AppendLine("      set promptText to promptText & return & return & \"Auto select:\" & return & defaultSummary");
        builder.AppendLine("    end if");
        builder.AppendLine("    set answer to button returned of (display dialog promptText with title \"Chummer Setup\" buttons {\"Choose manually\", \"Auto select\"} default button \"Auto select\" with icon note)");
        builder.AppendLine("    if answer is \"Auto select\" then");
        builder.AppendLine("      return \"auto\"");
        builder.AppendLine("    end if");
        builder.AppendLine("    return \"manual\"");
        builder.AppendLine("  else if commandName is \"select-apps\" then");
        builder.AppendLine("    set defaultCount to (item 1 of payload) as integer");
        builder.AppendLine("    set defaultItems to {}");
        builder.AppendLine("    if defaultCount > 0 then");
        builder.AppendLine("      set defaultItems to items 2 thru (1 + defaultCount) of payload");
        builder.AppendLine("    end if");
        builder.AppendLine("    set choiceStart to (2 + defaultCount)");
        builder.AppendLine("    set choiceItems to {}");
        builder.AppendLine("    if (count of payload) >= choiceStart then");
        builder.AppendLine("      set choiceItems to items choiceStart thru -1 of payload");
        builder.AppendLine("    end if");
        builder.AppendLine("    set picked to choose from list choiceItems with title \"Chummer Setup\" with prompt \"Choose which Chummer apps to install.\" default items defaultItems OK button name \"Install\" cancel button name \"Cancel\" with multiple selections allowed");
        builder.AppendLine("    if picked is false then error number -128");
        builder.AppendLine("    set AppleScript's text item delimiters to linefeed");
        builder.AppendLine("    return picked as text");
        builder.AppendLine("  else if commandName is \"install-location\" then");
        builder.AppendLine("    set answer to button returned of (display dialog \"Choose where to install the selected apps.\" with title \"Chummer Setup\" buttons {\"Home Applications\", \"Applications\"} default button \"Applications\" with icon note)");
        builder.AppendLine("    return answer");
        builder.AppendLine("  else if commandName is \"launch-behavior\" then");
        builder.AppendLine("    set answer to button returned of (display dialog \"After Chummer finishes installing, do you want the selected apps to open now? They will still be linked to this account either way.\" with title \"Chummer Setup\" buttons {\"Install Only\", \"Install and Open\"} default button \"Install and Open\" with icon note)");
        builder.AppendLine("    return answer");
        builder.AppendLine("  else if commandName is \"shortcut-location\" then");
        builder.AppendLine("    set answer to button returned of (display dialog \"Where should Chummer leave quick access after setup?\" with title \"Chummer Setup\" buttons {\"Applications Folder\", \"Desktop Links\"} default button \"Applications Folder\" with icon note)");
        builder.AppendLine("    return answer");
        builder.AppendLine("  else if commandName is \"complete\" then");
        builder.AppendLine("    set messageText to item 1 of payload");
        builder.AppendLine("    set folderPath to item 2 of payload");
        builder.AppendLine("    set answer to button returned of (display dialog messageText with title \"Chummer Setup\" buttons {\"Done\", \"Open Folder\"} default button \"Done\" with icon note)");
        builder.AppendLine("    if answer is \"Open Folder\" then");
        builder.AppendLine("      tell application \"Finder\" to open POSIX file folderPath");
        builder.AppendLine("    end if");
        builder.AppendLine("    return answer");
        builder.AppendLine("  end if");
        builder.AppendLine("  error \"unknown Chummer Setup action\" number 64");
        builder.AppendLine("end run");
        builder.AppendLine("APPLESCRIPT");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("print_banner() {");
        builder.AppendLine("  echo");
        builder.AppendLine("  echo \"============================================================\"");
        builder.AppendLine("  echo \" Chummer Setup\"");
        builder.AppendLine("  echo \" Guided Mac install for the current desktop preview\"");
        builder.AppendLine("  echo \"============================================================\"");
        builder.AppendLine("  echo");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("render_progress_bar() {");
        builder.AppendLine("  local current=\"$1\"");
        builder.AppendLine("  local total=\"$2\"");
        builder.AppendLine("  local label=\"$3\"");
        builder.AppendLine("  local width=26");
        builder.AppendLine("  local filled=$(( current * width / total ))");
        builder.AppendLine("  local empty=$(( width - filled ))");
        builder.AppendLine("  printf '\\n[%s%s] %d/%d %s\\n' \"$(printf '%*s' \"$filled\" '' | tr ' ' '#')\" \"$(printf '%*s' \"$empty\" '' | tr ' ' '.')\" \"$current\" \"$total\" \"$label\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("advance_progress() {");
        builder.AppendLine("  local label=\"$1\"");
        builder.AppendLine("  CURRENT_STEP=$((CURRENT_STEP + 1))");
        builder.AppendLine("  render_progress_bar \"$CURRENT_STEP\" \"$TOTAL_STEPS\" \"$label\"");
        builder.AppendLine("  notify_gui \"Chummer Setup\" \"$label\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("resolve_selected_indexes() {");
        builder.AppendLine("  local selection_output mode default_summary host_arch_label");
        builder.AppendLine("  seed_default_selected_indexes");
        builder.AppendLine("  host_arch_label=\"$(describe_arch \"$(current_host_arch)\")\"");
        builder.AppendLine("  default_summary=\"$(default_app_choices_summary)\"");
        builder.AppendLine("  if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("    run_gui_dialog welcome >/dev/null");
        builder.AppendLine("    mode=\"$(run_gui_dialog select-app-mode \"$host_arch_label\" \"$default_summary\")\"");
        builder.AppendLine("    if [[ \"$mode\" == \"manual\" ]]; then");
        builder.AppendLine("      selection_output=\"$(run_gui_dialog select-apps \"${#DEFAULT_APP_CHOICES[@]}\" \"${DEFAULT_APP_CHOICES[@]}\" \"${APP_CHOICES[@]}\")\"");
        builder.AppendLine("      while IFS= read -r line; do");
        builder.AppendLine("        [[ -n \"$line\" ]] || continue");
        builder.AppendLine("        for idx in \"${!APP_CHOICES[@]}\"; do");
        builder.AppendLine("          if [[ \"${APP_CHOICES[$idx]}\" == \"$line\" ]]; then");
        builder.AppendLine("            SELECTED_INDEXES+=(\"$idx\")");
        builder.AppendLine("          fi");
        builder.AppendLine("        done");
        builder.AppendLine("      done <<< \"$selection_output\"");
        builder.AppendLine("    fi");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"${#SELECTED_INDEXES[@]}\" -eq 0 ]]; then");
        builder.AppendLine("    for idx in \"${DEFAULT_SELECTED_INDEXES[@]}\"; do");
        builder.AppendLine("      SELECTED_INDEXES+=(\"$idx\")");
        builder.AppendLine("    done");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("resolve_install_location() {");
        builder.AppendLine("  local choice=\"Applications\"");
        builder.AppendLine("  if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("    choice=\"$(run_gui_dialog install-location)\"");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"$choice\" == \"Home Applications\" ]]; then");
        builder.AppendLine("    TARGET_ROOT=\"$HOME/Applications\"");
        builder.AppendLine("    INSTALL_SCOPE_DESCRIPTION=\"~/Applications\"");
        builder.AppendLine("    mkdir -p \"$TARGET_ROOT\"");
        builder.AppendLine("  else");
        builder.AppendLine("    TARGET_ROOT=\"/Applications\"");
        builder.AppendLine("    INSTALL_SCOPE_DESCRIPTION=\"/Applications\"");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("resolve_launch_behavior() {");
        builder.AppendLine("  if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("    local choice");
        builder.AppendLine("    choice=\"$(run_gui_dialog launch-behavior)\"");
        builder.AppendLine("    if [[ \"$choice\" == \"Install Only\" ]]; then");
        builder.AppendLine("      OPEN_SELECTED_AFTER_INSTALL=0");
        builder.AppendLine("    fi");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("resolve_shortcut_location() {");
        builder.AppendLine("  local choice=\"Applications Folder\"");
        builder.AppendLine("  if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("    choice=\"$(run_gui_dialog shortcut-location)\"");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"$choice\" == \"Desktop Links\" ]]; then");
        builder.AppendLine("    SHORTCUT_MODE=\"desktop\"");
        builder.AppendLine("    SHORTCUT_DESCRIPTION=\"Desktop links\"");
        builder.AppendLine("  else");
        builder.AppendLine("    SHORTCUT_MODE=\"applications\"");
        builder.AppendLine("    SHORTCUT_DESCRIPTION=\"Applications folder\"");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("shell_escape() {");
        builder.AppendLine("  printf '%q' \"$1\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("normalize_arch() {");
        builder.AppendLine("  local raw=\"${1:-}\"");
        builder.AppendLine("  case \"$(printf '%s' \"$raw\" | tr '[:upper:]' '[:lower:]')\" in");
        builder.AppendLine("    arm64|aarch64)");
        builder.AppendLine("      printf 'arm64'");
        builder.AppendLine("      ;;");
        builder.AppendLine("    x64|x86_64|amd64)");
        builder.AppendLine("      printf 'x64'");
        builder.AppendLine("      ;;");
        builder.AppendLine("    *)");
        builder.AppendLine("      printf '%s' \"$raw\"");
        builder.AppendLine("      ;;");
        builder.AppendLine("  esac");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("describe_arch() {");
        builder.AppendLine("  case \"$(normalize_arch \"${1:-}\")\" in");
        builder.AppendLine("    arm64)");
        builder.AppendLine("      printf 'Apple Silicon'");
        builder.AppendLine("      ;;");
        builder.AppendLine("    x64)");
        builder.AppendLine("      printf 'Intel'");
        builder.AppendLine("      ;;");
        builder.AppendLine("    *)");
        builder.AppendLine("      printf '%s' \"${1:-unknown}\"");
        builder.AppendLine("      ;;");
        builder.AppendLine("  esac");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("current_host_arch() {");
        builder.AppendLine("  normalize_arch \"$(uname -m)\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("append_default_index() {");
        builder.AppendLine("  local candidate=\"$1\"");
        builder.AppendLine("  local existing");
        builder.AppendLine("  for existing in \"${DEFAULT_SELECTED_INDEXES[@]:-}\"; do");
        builder.AppendLine("    if [[ \"$existing\" == \"$candidate\" ]]; then");
        builder.AppendLine("      return 0");
        builder.AppendLine("    fi");
        builder.AppendLine("  done");
        builder.AppendLine("  DEFAULT_SELECTED_INDEXES+=(\"$candidate\")");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("seed_default_selected_indexes() {");
        builder.AppendLine("  DEFAULT_SELECTED_INDEXES=()");
        builder.AppendLine("  DEFAULT_APP_CHOICES=()");
        builder.AppendLine("  local host_arch preferred_arch idx");
        builder.AppendLine("  host_arch=\"$(current_host_arch)\"");
        builder.AppendLine("  preferred_arch=\"${ARTIFACT_ARCHES[0]}\"");
        builder.AppendLine("  for idx in \"${!ARTIFACT_ARCHES[@]}\"; do");
        builder.AppendLine("    if [[ \"$(normalize_arch \"${ARTIFACT_ARCHES[$idx]}\")\" == \"$host_arch\" ]]; then");
        builder.AppendLine("      append_default_index \"$idx\"");
        builder.AppendLine("    fi");
        builder.AppendLine("  done");
        builder.AppendLine("  if [[ \"${#DEFAULT_SELECTED_INDEXES[@]}\" -eq 0 ]]; then");
        builder.AppendLine("    for idx in \"${!ARTIFACT_ARCHES[@]}\"; do");
        builder.AppendLine("      if [[ \"$(normalize_arch \"${ARTIFACT_ARCHES[$idx]}\")\" == \"$(normalize_arch \"$preferred_arch\")\" ]]; then");
        builder.AppendLine("        append_default_index \"$idx\"");
        builder.AppendLine("      fi");
        builder.AppendLine("    done");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"${#DEFAULT_SELECTED_INDEXES[@]}\" -eq 0 ]]; then");
        builder.AppendLine("    for idx in \"${!ARTIFACT_TITLES[@]}\"; do");
        builder.AppendLine("      append_default_index \"$idx\"");
        builder.AppendLine("    done");
        builder.AppendLine("  fi");
        builder.AppendLine("  for idx in \"${DEFAULT_SELECTED_INDEXES[@]}\"; do");
        builder.AppendLine("    DEFAULT_APP_CHOICES+=(\"${APP_CHOICES[$idx]}\")");
        builder.AppendLine("  done");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("default_app_choices_summary() {");
        builder.AppendLine("  if [[ \"${#DEFAULT_APP_CHOICES[@]}\" -eq 0 ]]; then");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  printf '%s\\n' \"${DEFAULT_APP_CHOICES[@]}\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("resolve_install_state_root() {");
        builder.AppendLine("  if [[ -n \"${CHUMMER_DESKTOP_STATE_ROOT:-}\" ]]; then");
        builder.AppendLine("    printf '%s/Chummer6' \"${CHUMMER_DESKTOP_STATE_ROOT%/}\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ -n \"${XDG_DATA_HOME:-}\" ]]; then");
        builder.AppendLine("    printf '%s/Chummer6' \"${XDG_DATA_HOME%/}\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  printf '%s/.local/share/Chummer6' \"$HOME\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("build_install_state_path() {");
        builder.AppendLine("  local head_id=\"$1\"");
        builder.AppendLine("  local artifact_arch");
        builder.AppendLine("  artifact_arch=\"$(normalize_arch \"$2\")\"");
        builder.AppendLine("  printf '%s/install-linking/%s/macos/%s/state.json' \"$(resolve_install_state_root)\" \"$head_id\" \"$artifact_arch\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("read_install_state_field() {");
        builder.AppendLine("  local state_path=\"$1\"");
        builder.AppendLine("  local field_name=\"$2\"");
        builder.AppendLine("  [[ -f \"$state_path\" ]] || return 1");
        builder.AppendLine("  /usr/bin/plutil -extract \"$field_name\" raw -o - \"$state_path\" 2>/dev/null");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("wait_for_claim_success() {");
        builder.AppendLine("  local state_path=\"$1\"");
        builder.AppendLine("  local timeout_seconds=\"$2\"");
        builder.AppendLine("  local elapsed=0");
        builder.AppendLine("  local claim_status grant_token claimed_at");
        builder.AppendLine("  while (( elapsed < timeout_seconds )); do");
        builder.AppendLine("    claim_status=\"$(read_install_state_field \"$state_path\" status || true)\"");
        builder.AppendLine("    grant_token=\"$(read_install_state_field \"$state_path\" grantToken || true)\"");
        builder.AppendLine("    claimed_at=\"$(read_install_state_field \"$state_path\" claimedAtUtc || true)\"");
        builder.AppendLine("    if [[ \"$claim_status\" == \"claimed\" && -n \"$grant_token\" && -n \"$claimed_at\" ]]; then");
        builder.AppendLine("      return 0");
        builder.AppendLine("    fi");
        builder.AppendLine("    sleep 1");
        builder.AppendLine("    elapsed=$((elapsed + 1))");
        builder.AppendLine("  done");
        builder.AppendLine("  return 1");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("verify_download_digest() {");
        builder.AppendLine("  local file_path=\"$1\"");
        builder.AppendLine("  local expected_digest=\"$2\"");
        builder.AppendLine("  [[ -n \"$expected_digest\" ]] || return 0");
        builder.AppendLine("  command -v shasum >/dev/null 2>&1 || { echo \"shasum is required to verify downloaded Mac installers.\" >&2; exit 1; }");
        builder.AppendLine("  local actual_digest normalized_expected");
        builder.AppendLine("  actual_digest=\"$(shasum -a 256 \"$file_path\" | awk '{print tolower($1)}')\"");
        builder.AppendLine("  normalized_expected=\"$(printf '%s' \"$expected_digest\" | tr '[:upper:]' '[:lower:]')\"");
        builder.AppendLine("  if [[ \"$actual_digest\" != \"$normalized_expected\" ]]; then");
        builder.AppendLine("    echo \"SHA-256 mismatch for $(basename \"$file_path\").\" >&2");
        builder.AppendLine("    echo \"Expected: $normalized_expected\" >&2");
        builder.AppendLine("    echo \"Actual:   $actual_digest\" >&2");
        builder.AppendLine("    rm -f \"$file_path\"");
        builder.AppendLine("    exit 1");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("run_privileged_shell() {");
        builder.AppendLine("  local command_text=\"$1\"");
        builder.AppendLine("  osascript - \"$command_text\" <<'APPLESCRIPT'");
        builder.AppendLine("on run argv");
        builder.AppendLine("  do shell script (item 1 of argv) with administrator privileges");
        builder.AppendLine("end run");
        builder.AppendLine("APPLESCRIPT");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("run_privileged_script() {");
        builder.AppendLine("  local script_path=\"$1\"");
        builder.AppendLine("  shift");
        builder.AppendLine("  local command_text");
        builder.AppendLine("  command_text=\"/bin/bash $(shell_escape \"$script_path\")\"");
        builder.AppendLine("  local arg");
        builder.AppendLine("  for arg in \"$@\"; do");
        builder.AppendLine("    command_text+=\" $(shell_escape \"$arg\")\"");
        builder.AppendLine("  done");
        builder.AppendLine("  run_privileged_shell \"$command_text\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("perform_staged_install() {");
        builder.AppendLine("  local app_source=\"$1\"");
        builder.AppendLine("  local target_app=\"$2\"");
        builder.AppendLine("  local app_name target_root staged_app backup_app had_backup=0");
        builder.AppendLine("  app_name=\"$(basename \"$target_app\")\"");
        builder.AppendLine("  target_root=\"$(dirname \"$target_app\")\"");
        builder.AppendLine("  staged_app=\"$target_root/.${app_name}.staged.$$\"");
        builder.AppendLine("  backup_app=\"$target_root/.${app_name}.backup.$$\"");
        builder.AppendLine("  rm -rf \"$staged_app\" \"$backup_app\"");
        builder.AppendLine("  ditto \"$app_source\" \"$staged_app\"");
        builder.AppendLine("  [[ -d \"$staged_app\" ]] || { echo \"Failed to stage $app_name before install.\" >&2; return 1; }");
        builder.AppendLine("  if [[ -e \"$target_app\" ]]; then");
        builder.AppendLine("    mv \"$target_app\" \"$backup_app\"");
        builder.AppendLine("    had_backup=1");
        builder.AppendLine("  fi");
        builder.AppendLine("  if mv \"$staged_app\" \"$target_app\"; then");
        builder.AppendLine("    rm -rf \"$backup_app\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  rm -rf \"$staged_app\"");
        builder.AppendLine("  if [[ \"$had_backup\" == \"1\" && -e \"$backup_app\" ]]; then");
        builder.AppendLine("    mv \"$backup_app\" \"$target_app\" || true");
        builder.AppendLine("  fi");
        builder.AppendLine("  echo \"Install swap failed for $app_name; the previous app bundle was restored.\" >&2");
        builder.AppendLine("  return 1");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("report_architecture_posture() {");
        builder.AppendLine("  local host_arch artifact_arch idx");
        builder.AppendLine("  host_arch=\"$(current_host_arch)\"");
        builder.AppendLine("  echo \"Current Mac architecture: $(describe_arch \"$host_arch\")\"");
        builder.AppendLine("  for idx in \"${SELECTED_INDEXES[@]}\"; do");
        builder.AppendLine("    artifact_arch=\"$(normalize_arch \"${ARTIFACT_ARCHES[$idx]}\")\"");
        builder.AppendLine("    [[ -n \"$artifact_arch\" ]] || continue");
        builder.AppendLine("    echo \"Selected build: ${APP_CHOICES[$idx]}\"");
        builder.AppendLine("    echo \"Published artifact: ${ARTIFACT_TITLES[$idx]}\"");
        builder.AppendLine("    if [[ \"$host_arch\" == \"arm64\" && \"$artifact_arch\" == \"x64\" ]]; then");
        builder.AppendLine("      INSTALL_WARNINGS+=(\"${ARTIFACT_TITLES[$idx]} targets Intel Mac hardware. macOS may prompt for Rosetta on Apple Silicon.\")");
        builder.AppendLine("    fi");
        builder.AppendLine("  done");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("wait_for_launch_observation() {");
        builder.AppendLine("  local target_app=\"$1\"");
        builder.AppendLine("  local attempt");
        builder.AppendLine("  for attempt in 1 2 3 4 5 6 7 8 9 10; do");
        builder.AppendLine("    if pgrep -f \"$target_app\" >/dev/null 2>&1; then");
        builder.AppendLine("      return 0");
        builder.AppendLine("    fi");
        builder.AppendLine("    sleep 1");
        builder.AppendLine("  done");
        builder.AppendLine("  return 1");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("launch_bundle_binary_with_claim() {");
        builder.AppendLine("  local target_app=\"$1\"");
        builder.AppendLine("  local claim_code=\"$2\"");
        builder.AppendLine("  local executable_path");
        builder.AppendLine("  executable_path=\"$(find \"$target_app/Contents/MacOS\" -maxdepth 1 -type f -perm -111 -print -quit)\"");
        builder.AppendLine("  if [[ -z \"$executable_path\" ]]; then");
        builder.AppendLine("    INSTALL_WARNINGS+=(\"Could not find a launchable executable in $target_app. Open it manually once if Installs does not show it yet.\")");
        builder.AppendLine("    return 1");
        builder.AppendLine("  fi");
        builder.AppendLine("  env CHUMMER_INSTALL_CLAIM_CODE=\"$claim_code\" CHUMMER_API_BASE_URL=\"$PUBLIC_BASE_URL\" CHUMMER_WEB_BASE_URL=\"$PUBLIC_BASE_URL\" \"$executable_path\" >/dev/null 2>&1 &");
        builder.AppendLine("  printf '%s' \"$!\"");
        builder.AppendLine("  return 0");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("build_claim_download_url() {");
        builder.AppendLine("  local base_url=\"$1\"");
        builder.AppendLine("  local claim_code=\"$2\"");
        builder.AppendLine("  if [[ -z \"$claim_code\" ]]; then");
        builder.AppendLine("    printf '%s' \"$base_url\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"$base_url\" == *\\?* ]]; then");
        builder.AppendLine("    printf '%s&claimCode=%s' \"$base_url\" \"$claim_code\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  printf '%s?claimCode=%s' \"$base_url\" \"$claim_code\"");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("create_desktop_link() {");
        builder.AppendLine("  local target_app=\"$1\"");
        builder.AppendLine("  local desktop_dir=\"$HOME/Desktop\"");
        builder.AppendLine("  local link_path=\"$desktop_dir/$(basename \"$target_app\")\"");
        builder.AppendLine("  if [[ ! -d \"$desktop_dir\" ]]; then");
        builder.AppendLine("    INSTALL_WARNINGS+=(\"Desktop links were requested, but $desktop_dir is not available on this Mac.\")");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  rm -f \"$link_path\"");
        builder.AppendLine("  if ln -s \"$target_app\" \"$link_path\"; then");
        builder.AppendLine("    echo \"Desktop link created: $link_path\"");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  INSTALL_WARNINGS+=(\"Could not create the Desktop link for $(basename \"$target_app\"). Open it from $target_app instead.\")");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("cleanup() {");
        builder.AppendLine("  for mount_point in \"${MOUNT_POINTS[@]:-}\"; do");
        builder.AppendLine("    if [[ -n \"$mount_point\" && -d \"$mount_point\" ]] && mount | grep -Fq \" on $mount_point \"; then");
        builder.AppendLine("      hdiutil detach \"$mount_point\" -quiet >/dev/null 2>&1 || true");
        builder.AppendLine("    fi");
        builder.AppendLine("  done");
        builder.AppendLine("  rm -rf \"$WORK_ROOT\"");
        builder.AppendLine("}");
        builder.AppendLine("trap cleanup EXIT");
        builder.AppendLine();
        builder.AppendLine("if supports_gui; then");
        builder.AppendLine("  GUI_ENABLED=1");
        builder.AppendLine("fi");
        builder.AppendLine();
        builder.AppendLine("print_banner");
        builder.AppendLine("resolve_selected_indexes");
        builder.AppendLine("resolve_install_location");
        builder.AppendLine("resolve_launch_behavior");
        builder.AppendLine("resolve_shortcut_location");
        builder.AppendLine("mkdir -p \"$DOWNLOAD_DIR\" \"$WORK_ROOT\"");
        builder.AppendLine("if [[ \"$GUI_ENABLED\" != \"1\" && \"$TARGET_ROOT\" == \"/Applications\" && ! -w \"$TARGET_ROOT\" ]]; then");
        builder.AppendLine("  TARGET_ROOT=\"$HOME/Applications\"");
        builder.AppendLine("  INSTALL_SCOPE_DESCRIPTION=\"~/Applications\"");
        builder.AppendLine("fi");
        builder.AppendLine();
        builder.AppendLine("if [[ \"$TARGET_ROOT\" != \"/Applications\" ]]; then");
        builder.AppendLine("  mkdir -p \"$TARGET_ROOT\"");
        builder.AppendLine("fi");
        builder.AppendLine();
        builder.AppendLine("declare -a INSTALLED_APPS=()");
        builder.AppendLine("declare -a INSTALLED_ARTIFACT_INDEXES=()");
        builder.AppendLine("declare -a MOUNT_POINTS=()");
        builder.AppendLine("TOTAL_STEPS=$((2 + ${#SELECTED_INDEXES[@]} * 4 + 1))");
        builder.AppendLine("advance_progress \"Preparing the guided Mac install\"");
        builder.AppendLine("echo \"Selected apps:\"");
        builder.AppendLine("for idx in \"${SELECTED_INDEXES[@]}\"; do");
        builder.AppendLine("  echo \" - ${APP_CHOICES[$idx]}\"");
        builder.AppendLine("done");
        builder.AppendLine("echo \"Install destination: $INSTALL_SCOPE_DESCRIPTION\"");
        builder.AppendLine("report_architecture_posture");
        builder.AppendLine("echo \"Quick access: $SHORTCUT_DESCRIPTION\"");
        builder.AppendLine("if [[ \"$OPEN_SELECTED_AFTER_INSTALL\" == \"1\" ]]; then");
        builder.AppendLine("  echo \"Finish behavior: open the selected apps when installation completes\"");
        builder.AppendLine("else");
        builder.AppendLine("  echo \"Finish behavior: link quietly and leave the apps closed in the foreground\"");
        builder.AppendLine("fi");
        builder.AppendLine("advance_progress \"Checking install destination permissions\"");
        builder.AppendLine("if [[ \"$TARGET_ROOT\" == \"/Applications\" && ! -w \"$TARGET_ROOT\" ]]; then");
        builder.AppendLine("  echo \"Installing into /Applications requires administrator approval.\"");
        builder.AppendLine("fi");
        builder.AppendLine();
        builder.AppendLine("install_artifact() {");
        builder.AppendLine("  local idx=\"$1\"");
        builder.AppendLine("  local artifact_title=\"${ARTIFACT_TITLES[$idx]}\"");
        builder.AppendLine("  local claim_code=\"${CLAIM_CODES[$idx]}\"");
        builder.AppendLine("  local download_url");
        builder.AppendLine("  local expected_sha256=\"${SHA256_DIGESTS[$idx]}\"");
        builder.AppendLine("  local dmg_name=\"${DMG_NAMES[$idx]}\"");
        builder.AppendLine("  local stage_root=\"$WORK_ROOT/$idx\"");
        builder.AppendLine("  local mount_point=\"$stage_root/mount\"");
        builder.AppendLine("  local dmg_path=\"$DOWNLOAD_DIR/$dmg_name\"");
        builder.AppendLine("  mkdir -p \"$stage_root\" \"$mount_point\"");
        builder.AppendLine("  MOUNT_POINTS+=(\"$mount_point\")");
        builder.AppendLine("  download_url=\"$(build_claim_download_url \"${DOWNLOAD_URLS[$idx]}\" \"$claim_code\")\"");
        builder.AppendLine("  advance_progress \"Downloading $artifact_title\"");
        builder.AppendLine("  echo \"Downloading $artifact_title to $dmg_path\"");
        builder.AppendLine("  local http_code");
        builder.AppendLine("  http_code=\"$(curl --silent --show-error --location --progress-bar --output \"$dmg_path\" --write-out '%{http_code}' \"$download_url\")\"");
        builder.AppendLine("  if [[ \"$http_code\" != \"200\" ]]; then");
        builder.AppendLine("    rm -f \"$dmg_path\"");
        builder.AppendLine("    echo \"The Mac setup handoff expired or could not download $artifact_title (HTTP $http_code).\" >&2");
        builder.AppendLine("    echo \"Re-open the Mac install handoff and copy a fresh Terminal command from: $DOWNLOADS_URL\" >&2");
        builder.AppendLine("    exit 1");
        builder.AppendLine("  fi");
        builder.AppendLine("  verify_download_digest \"$dmg_path\" \"$expected_sha256\"");
        builder.AppendLine("  advance_progress \"Mounting $artifact_title\"");
        builder.AppendLine("  echo \"Mounting installer image for $artifact_title at $mount_point\"");
        builder.AppendLine("  hdiutil attach \"$dmg_path\" -nobrowse -mountpoint \"$mount_point\" >/dev/null");
        builder.AppendLine("  local app_source");
        builder.AppendLine("  app_source=\"$(find \"$mount_point\" -maxdepth 2 -name '*.app' -print -quit)\"");
        builder.AppendLine("  if [[ -z \"$app_source\" ]]; then");
        builder.AppendLine("    echo \"No app bundle was found inside the mounted image for $artifact_title.\" >&2");
        builder.AppendLine("    exit 1");
        builder.AppendLine("  fi");
        builder.AppendLine("  local app_name");
        builder.AppendLine("  app_name=\"$(basename \"$app_source\")\"");
        builder.AppendLine("  local target_app=\"$TARGET_ROOT/$app_name\"");
        builder.AppendLine("  advance_progress \"Installing $artifact_title\"");
        builder.AppendLine("  echo \"Installing $artifact_title to $target_app\"");
        builder.AppendLine("  if [[ \"$TARGET_ROOT\" == \"/Applications\" && ! -w \"$TARGET_ROOT\" ]]; then");
        builder.AppendLine("    local privileged_script=\"$stage_root/install-into-applications.sh\"");
        builder.AppendLine("    cat > \"$privileged_script\" <<'SCRIPT'");
        builder.AppendLine("#!/usr/bin/env bash");
        builder.AppendLine("set -euo pipefail");
        builder.AppendLine("app_source=\"$1\"");
        builder.AppendLine("target_app=\"$2\"");
        builder.AppendLine("app_name=\"$(basename \"$target_app\")\"");
        builder.AppendLine("target_root=\"$(dirname \"$target_app\")\"");
        builder.AppendLine("staged_app=\"$target_root/.${app_name}.staged.$$\"");
        builder.AppendLine("backup_app=\"$target_root/.${app_name}.backup.$$\"");
        builder.AppendLine("had_backup=0");
        builder.AppendLine("rm -rf \"$staged_app\" \"$backup_app\"");
        builder.AppendLine("ditto \"$app_source\" \"$staged_app\"");
        builder.AppendLine("[[ -d \"$staged_app\" ]] || { echo \"Failed to stage $app_name before install.\" >&2; exit 1; }");
        builder.AppendLine("if [[ -e \"$target_app\" ]]; then");
        builder.AppendLine("  mv \"$target_app\" \"$backup_app\"");
        builder.AppendLine("  had_backup=1");
        builder.AppendLine("fi");
        builder.AppendLine("if mv \"$staged_app\" \"$target_app\"; then");
        builder.AppendLine("  rm -rf \"$backup_app\"");
        builder.AppendLine("  exit 0");
        builder.AppendLine("fi");
        builder.AppendLine("rm -rf \"$staged_app\"");
        builder.AppendLine("if [[ \"$had_backup\" == \"1\" && -e \"$backup_app\" ]]; then");
        builder.AppendLine("  mv \"$backup_app\" \"$target_app\" || true");
        builder.AppendLine("fi");
        builder.AppendLine("echo \"Install swap failed for $app_name; the previous app bundle was restored.\" >&2");
        builder.AppendLine("exit 1");
        builder.AppendLine("SCRIPT");
        builder.AppendLine("    chmod 700 \"$privileged_script\"");
        builder.AppendLine("    run_privileged_script \"$privileged_script\" \"$app_source\" \"$target_app\"");
        builder.AppendLine("  else");
        builder.AppendLine("    perform_staged_install \"$app_source\" \"$target_app\"");
        builder.AppendLine("  fi");
        builder.AppendLine("  hdiutil detach \"$mount_point\" -quiet >/dev/null || true");
        builder.AppendLine("  if [[ \"$SHORTCUT_MODE\" == \"desktop\" ]]; then");
        builder.AppendLine("    create_desktop_link \"$target_app\"");
        builder.AppendLine("  fi");
        builder.AppendLine("  INSTALLED_APPS+=(\"$target_app\")");
        builder.AppendLine("  INSTALLED_ARTIFACT_INDEXES+=(\"$idx\")");
        builder.AppendLine("}");
        builder.AppendLine("launch_installed_app() {");
        builder.AppendLine("  local installed_idx=\"$1\"");
        builder.AppendLine("  local artifact_idx=\"${INSTALLED_ARTIFACT_INDEXES[$installed_idx]}\"");
        builder.AppendLine("  local target_app=\"${INSTALLED_APPS[$installed_idx]}\"");
        builder.AppendLine("  local claim_code=\"${CLAIM_CODES[$artifact_idx]}\"");
        builder.AppendLine("  local head_id=\"${HEAD_IDS[$artifact_idx]}\"");
        builder.AppendLine("  local artifact_arch=\"${ARTIFACT_ARCHES[$artifact_idx]}\"");
        builder.AppendLine("  local artifact_title=\"${ARTIFACT_TITLES[$artifact_idx]}\"");
        builder.AppendLine("  local state_path");
        builder.AppendLine("  local launch_pid");
        builder.AppendLine("  local claim_message claim_error claim_status");
        builder.AppendLine("  state_path=\"$(build_install_state_path \"$head_id\" \"$artifact_arch\")\"");
        builder.AppendLine("  advance_progress \"Linking $artifact_title to this account\"");
        builder.AppendLine("  echo \"Linking $artifact_title to this account...\"");
        builder.AppendLine("  if [[ -z \"$claim_code\" ]]; then");
        builder.AppendLine("    INSTALL_WARNINGS+=(\"$artifact_title could not find the embedded short-lived install claim for this build. Re-open the current Mac install command from $DOWNLOADS_URL and run it again.\")");
        builder.AppendLine("    return 0");
        builder.AppendLine("  fi");
        builder.AppendLine("  launch_pid=\"$(launch_bundle_binary_with_claim \"$target_app\" \"$claim_code\")\" || {");
        builder.AppendLine("    return 0");
        builder.AppendLine("  }");
        builder.AppendLine("  if ! wait_for_launch_observation \"$target_app\"; then");
        builder.AppendLine("    INSTALL_WARNINGS+=(\"$artifact_title did not stay running long enough to confirm first-launch linking. Open it once manually from $target_app if Installs does not show it yet.\")");
        builder.AppendLine("  fi");
        builder.AppendLine("  if wait_for_claim_success \"$state_path\" 25; then");
        builder.AppendLine("    LINKED_CONFIRMED_COUNT=$((LINKED_CONFIRMED_COUNT + 1))");
        builder.AppendLine("    claim_message=\"$(read_install_state_field \"$state_path\" lastClaimMessage || true)\"");
        builder.AppendLine("    if [[ -n \"$claim_message\" ]]; then");
        builder.AppendLine("      echo \"$artifact_title: $claim_message\"");
        builder.AppendLine("    else");
        builder.AppendLine("      echo \"$artifact_title linked successfully.\"");
        builder.AppendLine("    fi");
        builder.AppendLine("  else");
        builder.AppendLine("    claim_error=\"$(read_install_state_field \"$state_path\" lastClaimError || true)\"");
        builder.AppendLine("    claim_status=\"$(read_install_state_field \"$state_path\" status || true)\"");
        builder.AppendLine("    if [[ -n \"$claim_error\" ]]; then");
        builder.AppendLine("      INSTALL_WARNINGS+=(\"$artifact_title could not confirm account linking automatically: $claim_error Re-run the current Mac install command or open $target_app manually once if Installs does not show it yet.\")");
        builder.AppendLine("    elif [[ -n \"$claim_status\" ]]; then");
        builder.AppendLine("      INSTALL_WARNINGS+=(\"$artifact_title finished first-launch work with status '$claim_status' instead of a confirmed linked state. Re-run the current Mac install command or open $target_app manually once if Installs does not show it yet.\")");
        builder.AppendLine("    else");
        builder.AppendLine("      INSTALL_WARNINGS+=(\"$artifact_title did not write a confirmed install-link receipt yet. Re-run the current Mac install command or open $target_app manually once if Installs does not show it yet.\")");
        builder.AppendLine("    fi");
        builder.AppendLine("  fi");
        builder.AppendLine("  if [[ \"$OPEN_SELECTED_AFTER_INSTALL\" == \"1\" && \"${LAUNCH_AFTER_INSTALL[$artifact_idx]}\" == \"1\" ]]; then");
        builder.AppendLine("    if [[ -n \"$launch_pid\" ]]; then");
        builder.AppendLine("      kill \"$launch_pid\" >/dev/null 2>&1 || true");
        builder.AppendLine("      wait \"$launch_pid\" >/dev/null 2>&1 || true");
        builder.AppendLine("    fi");
        builder.AppendLine("    open -n \"$target_app\" >/dev/null 2>&1 || true");
        builder.AppendLine("  else");
        builder.AppendLine("    sleep 2");
        builder.AppendLine("    if [[ -n \"$launch_pid\" ]]; then");
        builder.AppendLine("      kill \"$launch_pid\" >/dev/null 2>&1 || true");
        builder.AppendLine("      wait \"$launch_pid\" >/dev/null 2>&1 || true");
        builder.AppendLine("    fi");
        builder.AppendLine("  fi");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("for idx in \"${SELECTED_INDEXES[@]}\"; do");
        builder.AppendLine("  install_artifact \"$idx\"");
        builder.AppendLine("done");
        builder.AppendLine();
        builder.AppendLine("echo");
        builder.AppendLine("echo \"Installed Mac desktop builds:\"");
        builder.AppendLine("for target_app in \"${INSTALLED_APPS[@]}\"; do");
        builder.AppendLine("  echo \" - $target_app\"");
        builder.AppendLine("done");
        builder.AppendLine("echo \"Running a first-launch link check for the selected installs...\"");
        builder.AppendLine("for install_idx in \"${!INSTALLED_APPS[@]}\"; do");
        builder.AppendLine("  launch_installed_app \"$install_idx\"");
        builder.AppendLine("done");
        builder.AppendLine("advance_progress \"Finishing Chummer Setup\"");
        builder.AppendLine("echo");
        builder.AppendLine("echo \"Confirmed linked installs: $LINKED_CONFIRMED_COUNT / ${#INSTALLED_APPS[@]}\"");
        builder.AppendLine("if [[ \"$LINKED_CONFIRMED_COUNT\" -eq \"${#INSTALLED_APPS[@]}\" ]]; then");
        builder.AppendLine("  echo \"The selected Chummer app or apps were installed and linked to this account.\"");
        builder.AppendLine("  echo \"When you open them again later, they should already be linked to this account.\"");
        builder.AppendLine("  COMPLETION_MESSAGE=\"The selected Chummer apps are installed in $INSTALL_SCOPE_DESCRIPTION and verified as linked to this account.\"");
        builder.AppendLine("else");
        builder.AppendLine("  echo \"The selected Chummer app or apps were installed, but setup could not confirm linking for every app yet.\"");
        builder.AppendLine("  echo \"If Installs does not show them, rerun the current install command or open the app manually once.\"");
        builder.AppendLine("  COMPLETION_MESSAGE=\"The selected Chummer apps are installed in $INSTALL_SCOPE_DESCRIPTION, but setup could not confirm linking for every app yet. Review the setup notes before closing this window.\"");
        builder.AppendLine("fi");
        builder.AppendLine("if [[ \"${#INSTALL_WARNINGS[@]}\" -gt 0 ]]; then");
        builder.AppendLine("  echo");
        builder.AppendLine("  echo \"Setup notes:\"");
        builder.AppendLine("  warning=''");
        builder.AppendLine("  for warning in \"${INSTALL_WARNINGS[@]}\"; do");
        builder.AppendLine("    echo \" - $warning\"");
        builder.AppendLine("  done");
        builder.AppendLine("fi");
        builder.AppendLine("echo \"Installs: $ACCOUNT_URL\"");
        builder.AppendLine("echo \"Downloads shelf: $DOWNLOADS_URL\"");
        builder.AppendLine("echo \"Help: $HELP_URL\"");
        builder.AppendLine("if [[ \"$GUI_ENABLED\" == \"1\" ]]; then");
        builder.AppendLine("  run_gui_dialog complete \"$COMPLETION_MESSAGE\" \"$TARGET_ROOT\" >/dev/null || true");
        builder.AppendLine("fi");
        return builder.ToString();
    }

    internal static string RenderLinuxInstallBootstrapScript(
        IReadOnlyList<GuidedBootstrapArtifact> artifacts,
        string publicBaseUrl,
        string accountUrl,
        string downloadsUrl,
        string helpUrl)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        if (artifacts.Count == 0)
        {
            throw new ArgumentException("at least one Linux bootstrap artifact is required.", nameof(artifacts));
        }

        StringBuilder artifactBlock = new();
        foreach (GuidedBootstrapArtifact artifact in artifacts)
        {
            artifactBlock.Append("ARTIFACT_IDS+=(").Append(SingleQuoteShellValue(artifact.ArtifactId)).AppendLine(")");
            artifactBlock.Append("HEAD_IDS+=(").Append(SingleQuoteShellValue(artifact.HeadId)).AppendLine(")");
            artifactBlock.Append("ARTIFACT_TITLES+=(").Append(SingleQuoteShellValue(artifact.Title)).AppendLine(")");
            artifactBlock.Append("SHORT_LABELS+=(").Append(SingleQuoteShellValue(artifact.ShortLabel)).AppendLine(")");
            artifactBlock.Append("DOWNLOAD_URLS+=(").Append(SingleQuoteShellValue(artifact.DownloadUrl)).AppendLine(")");
            artifactBlock.Append("CLAIM_URLS+=(").Append(SingleQuoteShellValue(artifact.ClaimUrl)).AppendLine(")");
            artifactBlock.Append("SHA256_DIGESTS+=(").Append(SingleQuoteShellValue(artifact.Sha256 ?? string.Empty)).AppendLine(")");
            artifactBlock.Append("PACKAGE_NAMES+=(").Append(SingleQuoteShellValue(artifact.PackageName)).AppendLine(")");
            artifactBlock.Append("ARTIFACT_ARCHES+=(").Append(SingleQuoteShellValue(artifact.Architecture ?? string.Empty)).AppendLine(")");
            artifactBlock.Append("LAUNCH_AFTER_INSTALL+=(").Append(artifact.LaunchAfterInstall ? "1" : "0").AppendLine(")");
            artifactBlock.Append("INSTALL_FOLDERS+=(").Append(SingleQuoteShellValue(artifact.InstallFolderName)).AppendLine(")");
            artifactBlock.Append("EXECUTABLE_NAMES+=(").Append(SingleQuoteShellValue(artifact.ExecutableName)).AppendLine(")");
            artifactBlock.Append("WRAPPER_NAMES+=(").Append(SingleQuoteShellValue(artifact.LauncherName)).AppendLine(")");
            artifactBlock.Append("DESKTOP_ENTRY_NAMES+=(").Append(SingleQuoteShellValue(artifact.DesktopEntryName)).AppendLine(")");
        }

        string template = """
#!/usr/bin/env bash
set -euo pipefail

PUBLIC_BASE_URL='__PUBLIC_BASE_URL__'
ACCOUNT_URL='__ACCOUNT_URL__'
DOWNLOADS_URL='__DOWNLOADS_URL__'
HELP_URL='__HELP_URL__'

ARTIFACT_IDS=()
HEAD_IDS=()
ARTIFACT_TITLES=()
SHORT_LABELS=()
DOWNLOAD_URLS=()
CLAIM_URLS=()
SHA256_DIGESTS=()
PACKAGE_NAMES=()
ARTIFACT_ARCHES=()
LAUNCH_AFTER_INSTALL=()
INSTALL_FOLDERS=()
EXECUTABLE_NAMES=()
WRAPPER_NAMES=()
DESKTOP_ENTRY_NAMES=()
__ARTIFACT_BLOCK__

progress_step=0
progress_total=6
GUI_ENABLED=0
if command -v zenity >/dev/null 2>&1; then
  GUI_ENABLED=1
fi

print_banner() {
  echo "============================================================"
  echo " Chummer Setup"
  echo " Guided Linux install for the current desktop preview"
  echo "============================================================"
  echo
}

render_progress_bar() {
  local percent="$1"
  local filled=$(( percent / 4 ))
  local empty=$(( 25 - filled ))
  printf "["
  if (( filled > 0 )); then
    printf '%*s' "$filled" '' | tr ' ' '#'
  fi
  if (( empty > 0 )); then
    printf '%*s' "$empty" '' | tr ' ' '.'
  fi
  printf "]"
}

advance_progress() {
  progress_step=$((progress_step + 1))
  local message="$1"
  local percent=$(( progress_step * 100 / progress_total ))
  echo
  render_progress_bar "$percent"
  echo " ${progress_step}/${progress_total} ${message}"
}

detect_host_arch() {
  local machine
  machine="$(uname -m | tr '[:upper:]' '[:lower:]')"
  case "$machine" in
    arm64|aarch64) echo "arm64" ;;
    *) echo "x64" ;;
  esac
}

host_arch_label() {
  case "${1:-}" in
    arm64) echo "ARM64" ;;
    *) echo "x64" ;;
  esac
}

default_selected_indexes() {
  local host_arch="$1"
  local matches=()
  local idx
  for idx in "${!ARTIFACT_IDS[@]}"; do
    if [[ "${ARTIFACT_ARCHES[$idx]}" == "$host_arch" ]]; then
      matches+=("$idx")
    fi
  done

  if [[ "${#matches[@]}" -gt 0 ]]; then
    printf '%s\n' "${matches[@]}"
    return
  fi

  for idx in "${!ARTIFACT_IDS[@]}"; do
    printf '%s\n' "$idx"
  done
}

read_console_choice() {
  local prompt="$1"
  shift
  local default_index="$1"
  shift
  local choices=("$@")
  echo "$prompt"
  local idx=0
  for choice in "${choices[@]}"; do
    local marker=" "
    if [[ "$idx" == "$default_index" ]]; then
      marker="*"
    fi
    printf '  [%d] %s %s\n' "$((idx + 1))" "$marker" "$choice"
    idx=$((idx + 1))
  done
  while true; do
    read -r -p "Choose 1-${#choices[@]} (blank = $((default_index + 1))): " answer
    if [[ -z "${answer:-}" ]]; then
      printf '%s\n' "${choices[$default_index]}"
      return
    fi
    if [[ "$answer" =~ ^[0-9]+$ ]] && (( answer >= 1 && answer <= ${#choices[@]} )); then
      printf '%s\n' "${choices[$((answer - 1))]}"
      return
    fi
  done
}

choose_mode() {
  local host_arch="$1"
  local default_summary="$2"
  local prompt="Auto select the matching $(host_arch_label "$host_arch") builds for this machine, or choose manually?"
  prompt+=$'\n\n'"Auto select:"$'\n'"$default_summary"
  if [[ "$GUI_ENABLED" == "1" ]]; then
    local choice
    choice="$(zenity --list --title='Chummer Setup' --text="$prompt" --radiolist --column='' --column='Mode' TRUE 'Auto select' FALSE 'Choose manually' --height=240 --width=520 2>/dev/null || true)"
    if [[ -n "${choice:-}" ]]; then
      printf '%s\n' "$choice"
      return
    fi
  fi
  read_console_choice "$prompt" 0 "Auto select" "Choose manually"
}

choose_manual_indexes() {
  local host_arch="$1"
  local defaults=()
  mapfile -t defaults < <(default_selected_indexes "$host_arch")
  if [[ "$GUI_ENABLED" == "1" ]]; then
    local args=()
    local idx
    for idx in "${!ARTIFACT_IDS[@]}"; do
      local is_default="FALSE"
      local default_idx
      for default_idx in "${defaults[@]}"; do
        if [[ "$default_idx" == "$idx" ]]; then
          is_default="TRUE"
          break
        fi
      done
      args+=("$is_default" "$idx" "${SHORT_LABELS[$idx]}")
    done
    local output
    output="$(zenity --list --title='Chummer Setup' --text='Choose which Chummer desktop apps to install now.' --checklist --column='' --column='Index' --column='App' "${args[@]}" --separator='|' --height=320 --width=640 2>/dev/null || true)"
    if [[ -n "${output:-}" ]]; then
      tr '|' '\n' <<<"$output"
      return
    fi
  fi
  echo "Choose which Chummer desktop apps to install now."
  local idx
  for idx in "${!ARTIFACT_IDS[@]}"; do
    local marker=" "
    local default_idx
    for default_idx in "${defaults[@]}"; do
      if [[ "$default_idx" == "$idx" ]]; then
        marker="*"
        break
      fi
    done
    printf '  [%d] %s %s\n' "$((idx + 1))" "$marker" "${SHORT_LABELS[$idx]}"
  done
  read -r -p "Enter comma-separated numbers (blank keeps Auto select defaults): " answer
  if [[ -z "${answer:-}" ]]; then
    printf '%s\n' "${defaults[@]}"
    return
  fi
  tr ',' '\n' <<<"$answer" | while read -r token; do
    token="$(echo "$token" | xargs)"
    if [[ "$token" =~ ^[0-9]+$ ]] && (( token >= 1 && token <= ${#ARTIFACT_IDS[@]} )); then
      echo "$((token - 1))"
    fi
  done | awk '!seen[$0]++'
}

choose_install_scope() {
  local default_root="${HOME}/.local/opt/chummer6"
  if [[ "$GUI_ENABLED" == "1" ]]; then
    local choice
    choice="$(zenity --list --title='Chummer Setup' --text="Choose where to install the selected apps." --radiolist --column='' --column='Location' TRUE "User-local (${default_root})" FALSE 'System root (/opt/chummer6)' --height=220 --width=520 2>/dev/null || true)"
    case "$choice" in
      *"/opt/chummer6"*) echo "system:/opt/chummer6" ; return ;;
      *"${default_root}"*) echo "user:${default_root}" ; return ;;
    esac
  fi
  local choice
  choice="$(read_console_choice "Choose where to install the selected apps." 0 "User-local (${default_root})" "System root (/opt/chummer6)")"
  case "$choice" in
    *"/opt/chummer6"*) echo "system:/opt/chummer6" ;;
    *) echo "user:${default_root}" ;;
  esac
}

choose_shortcut_mode() {
  if [[ "$GUI_ENABLED" == "1" ]]; then
    local choice
    choice="$(zenity --list --title='Chummer Setup' --text='Where should Chummer leave quick access after setup?' --radiolist --column='' --column='Links' TRUE 'Applications menu only' FALSE 'Desktop links' FALSE 'Both' --height=220 --width=520 2>/dev/null || true)"
    case "$choice" in
      'Desktop links') echo "desktop" ; return ;;
      'Both') echo "both" ; return ;;
      'Applications menu only') echo "menu" ; return ;;
    esac
  fi
  local choice
  choice="$(read_console_choice 'Where should Chummer leave quick access after setup?' 0 'Applications menu only' 'Desktop links' 'Both')"
  case "$choice" in
    'Desktop links') echo "desktop" ;;
    'Both') echo "both" ;;
    *) echo "menu" ;;
  esac
}

choose_open_after_install() {
  if [[ "$GUI_ENABLED" == "1" ]]; then
    if zenity --question --title='Chummer Setup' --text='After Chummer finishes installing, should it open the selected app when setup is done?' --ok-label='Open when done' --cancel-label='Finish closed' 2>/dev/null; then
      echo "1"
      return
    fi
  fi
  local choice
  choice="$(read_console_choice 'After Chummer finishes installing, should it open the selected app when setup is done?' 0 'Open when done' 'Finish closed')"
  if [[ "$choice" == 'Open when done' ]]; then
    echo "1"
  else
    echo "0"
  fi
}

verify_download_digest() {
  local downloaded_path="$1"
  local expected_sha="$2"
  if [[ -z "${expected_sha:-}" ]]; then
    return 0
  fi
  local actual_sha
  if command -v sha256sum >/dev/null 2>&1; then
    actual_sha="$(sha256sum "$downloaded_path" | awk '{print tolower($1)}')"
  else
    actual_sha="$(shasum -a 256 "$downloaded_path" | awk '{print tolower($1)}')"
  fi
  if [[ "$actual_sha" != "$(echo "$expected_sha" | tr '[:upper:]' '[:lower:]')" ]]; then
    echo "SHA-256 mismatch for $downloaded_path" >&2
    exit 1
  fi
}

run_privileged_script() {
  local script_path="$1"
  shift
  chmod 700 "$script_path"
  if command -v sudo >/dev/null 2>&1; then
    sudo "$script_path" "$@"
  else
    echo "sudo is required for a system-wide Linux install root." >&2
    exit 1
  fi
}

write_wrapper_script() {
  local wrapper_path="$1"
  local target_binary="$2"
  mkdir -p "$(dirname "$wrapper_path")"
  cat >"$wrapper_path" <<SCRIPT
#!/usr/bin/env bash
exec "$target_binary" "\$@"
SCRIPT
  chmod 755 "$wrapper_path"
}

write_desktop_entry() {
  local desktop_path="$1"
  local app_name="$2"
  local exec_path="$3"
  local icon_path="${4:-}"
  mkdir -p "$(dirname "$desktop_path")"
  cat >"$desktop_path" <<ENTRY
[Desktop Entry]
Type=Application
Name=$app_name
Exec=$exec_path
$( [[ -n "$icon_path" ]] && printf 'Icon=%s\n' "$icon_path" )
Terminal=false
Categories=Game;
ENTRY
  chmod 755 "$desktop_path"
}

create_desktop_link() {
  local desktop_entry_path="$1"
  local short_label="$2"
  mkdir -p "${HOME}/Desktop"
  cp "$desktop_entry_path" "${HOME}/Desktop/${short_label}.desktop"
  chmod 755 "${HOME}/Desktop/${short_label}.desktop"
  echo "Desktop link created: ${HOME}/Desktop/${short_label}.desktop"
}

read_install_state_field() {
  local state_path="$1"
  local field_name="$2"
  python3 - "$state_path" "$field_name" <<'PY'
import json
import pathlib
import sys

path = pathlib.Path(sys.argv[1])
field = sys.argv[2]
if not path.is_file():
    sys.exit(0)

try:
    data = json.loads(path.read_text(encoding="utf-8"))
except Exception:
    sys.exit(0)

value = data.get(field)
if value is None:
    sys.exit(0)

print(str(value))
PY
}

wait_for_claim_success() {
  local state_path="$1"
  local timeout_seconds="$2"
  local attempt=0
  while (( attempt < timeout_seconds )); do
    local status grant claimed_at
    status="$(read_install_state_field "$state_path" status)"
    grant="$(read_install_state_field "$state_path" grantToken)"
    claimed_at="$(read_install_state_field "$state_path" claimedAtUtc)"
    if [[ "$status" == "claimed" && -n "$grant" && -n "$claimed_at" ]]; then
      return 0
    fi
    sleep 1
    attempt=$((attempt + 1))
  done
  return 1
}

fetch_install_claim_code() {
  local claim_url="$1"
  python3 - "$claim_url" <<'PY'
import json
import sys
import urllib.error
import urllib.request

url = sys.argv[1]
request = urllib.request.Request(url, headers={"User-Agent": "ChummerSetup/1.0"})
with urllib.request.urlopen(request, timeout=30) as response:
    payload = json.load(response)
claim_code = str(payload.get("claimCode") or "").strip()
if not claim_code:
    raise SystemExit(1)
print(claim_code)
PY
}

resolve_install_state_root() {
  if [[ -n "${XDG_DATA_HOME:-}" ]]; then
    printf '%s\n' "$XDG_DATA_HOME"
  else
    printf '%s\n' "${HOME}/.local/share"
  fi
}

build_install_state_path() {
  local head_id="$1"
  local artifact_arch="$2"
  printf '%s/install-linking/%s/linux/%s/state.json\n' "$(resolve_install_state_root)/Chummer6" "$head_id" "$artifact_arch"
}

build_pending_claim_code_path() {
  local head_id="$1"
  local artifact_arch="$2"
  printf '%s/install-linking/%s/linux/%s/pending-claim-code.txt\n' "$(resolve_install_state_root)/Chummer6" "$head_id" "$artifact_arch"
}

persist_pending_claim_code() {
  local head_id="$1"
  local artifact_arch="$2"
  local claim_code="$3"
  local pending_path
  pending_path="$(build_pending_claim_code_path "$head_id" "$artifact_arch")"
  mkdir -p "$(dirname "$pending_path")"
  printf '%s\n' "$claim_code" >"$pending_path"
}

install_artifact() {
  local idx="$1"
  local download_root="$2"
  local install_root="$3"
  local install_mode="$4"
  local shortcut_mode="$5"
  local artifact_title="${ARTIFACT_TITLES[$idx]}"
  local package_name="${PACKAGE_NAMES[$idx]}"
  local install_folder="${INSTALL_FOLDERS[$idx]}"
  local executable_name="${EXECUTABLE_NAMES[$idx]}"
  local launcher_name="${WRAPPER_NAMES[$idx]}"
  local desktop_entry_name="${DESKTOP_ENTRY_NAMES[$idx]}"
  local download_path="${download_root}/${package_name}"
  local staging_root="${download_root}/extract-${idx}"
  local extracted_root="${staging_root}/opt/chummer6/${install_folder}"
  local target_dir="${install_root}/${install_folder}"
  local icon_target="${target_dir}/chummer-icon.png"
  local launcher_target
  local desktop_entry_target

  advance_progress "Downloading ${artifact_title}"
  echo "Downloading ${artifact_title} to ${download_path}"
  curl -fsSL "${DOWNLOAD_URLS[$idx]}" -o "$download_path"
  verify_download_digest "$download_path" "${SHA256_DIGESTS[$idx]}"

  advance_progress "Installing ${artifact_title}"
  rm -rf "$staging_root"
  mkdir -p "$staging_root"
  dpkg-deb -x "$download_path" "$staging_root"
  if [[ ! -d "$extracted_root" ]]; then
    echo "Expected package root not found for ${artifact_title}: $extracted_root" >&2
    exit 1
  fi

  if [[ "$install_mode" == "system" && ! -w "$install_root" ]]; then
    local privileged_script="${download_root}/install-${idx}.sh"
    cat >"$privileged_script" <<'SCRIPT'
#!/usr/bin/env bash
set -euo pipefail
source_dir="$1"
target_dir="$2"
mkdir -p "$(dirname "$target_dir")"
rm -rf "$target_dir"
cp -a "$source_dir" "$target_dir"
SCRIPT
    run_privileged_script "$privileged_script" "$extracted_root" "$target_dir"
  else
    mkdir -p "$(dirname "$target_dir")"
    rm -rf "$target_dir"
    cp -a "$extracted_root" "$target_dir"
  fi

  if [[ "$install_mode" == "system" ]]; then
    launcher_target="/usr/local/bin/${launcher_name}"
    desktop_entry_target="/usr/local/share/applications/${desktop_entry_name}"
  else
    launcher_target="${HOME}/.local/bin/${launcher_name}"
    desktop_entry_target="${HOME}/.local/share/applications/${desktop_entry_name}"
  fi

  if [[ "$install_mode" == "system" && ( ! -w /usr/local/bin || ! -w /usr/local/share/applications ) ]]; then
    local shortcuts_script="${download_root}/shortcuts-${idx}.sh"
    cat >"$shortcuts_script" <<SCRIPT
#!/usr/bin/env bash
set -euo pipefail
mkdir -p /usr/local/bin
mkdir -p /usr/local/share/applications
cat >"${launcher_target}" <<WRAP
#!/usr/bin/env bash
exec "${target_dir}/${executable_name}" "\$@"
WRAP
chmod 755 "${launcher_target}"
cat >"${desktop_entry_target}" <<ENTRY
[Desktop Entry]
Type=Application
Name=${SHORT_LABELS[$idx]}
Exec=${launcher_target}
Icon=${icon_target}
Terminal=false
Categories=Game;
ENTRY
chmod 755 "${desktop_entry_target}"
SCRIPT
    run_privileged_script "$shortcuts_script"
  else
    write_wrapper_script "$launcher_target" "${target_dir}/${executable_name}"
    write_desktop_entry "$desktop_entry_target" "${SHORT_LABELS[$idx]}" "$launcher_target" "$icon_target"
  fi

  if [[ "$shortcut_mode" == "desktop" || "$shortcut_mode" == "both" ]]; then
    create_desktop_link "$desktop_entry_target" "${SHORT_LABELS[$idx]}"
  fi

  INSTALLED_PATHS+=("${target_dir}")
  INSTALLED_ARTIFACT_INDEXES+=("$idx")
  local claim_code
  local claim_url="${CLAIM_URLS[$idx]}"
  local head_id="${HEAD_IDS[$idx]}"
  local artifact_arch="${ARTIFACT_ARCHES[$idx]}"
  claim_code="$(fetch_install_claim_code "$claim_url")" || {
    INSTALL_WARNINGS+=("${artifact_title} could not fetch a short-lived setup ticket for account linking. Setup will continue, but Installs may stay guest-only until you rerun the guided installer.")
    return 0
  }
  persist_pending_claim_code "$head_id" "$artifact_arch" "$claim_code"
  LINKED_CONFIRMED_COUNT=$((LINKED_CONFIRMED_COUNT + 1))
  echo "${artifact_title} is staged to finish account linking on first open."
}

launch_installed_app() {
  local installed_idx="$1"
  local artifact_idx="${INSTALLED_ARTIFACT_INDEXES[$installed_idx]}"
  local target_dir="${INSTALLED_PATHS[$installed_idx]}"
  local executable_path="${target_dir}/${EXECUTABLE_NAMES[$artifact_idx]}"
  local artifact_title="${ARTIFACT_TITLES[$artifact_idx]}"
  if [[ "$OPEN_SELECTED_AFTER_INSTALL" == "1" && "${LAUNCH_AFTER_INSTALL[$artifact_idx]}" == "1" ]]; then
    advance_progress "Opening ${artifact_title}"
    echo "Opening ${artifact_title}..."
    "$executable_path" >/dev/null 2>&1 &
  fi
}

print_banner
advance_progress "Preparing the guided Linux install"
HOST_ARCH="$(detect_host_arch)"
mapfile -t DEFAULT_SELECTED_INDEXES < <(default_selected_indexes "$HOST_ARCH")
DEFAULT_SUMMARY=""
for idx in "${DEFAULT_SELECTED_INDEXES[@]}"; do
  DEFAULT_SUMMARY+="${SHORT_LABELS[$idx]}"$'\n'
done
SELECTION_MODE="$(choose_mode "$HOST_ARCH" "$DEFAULT_SUMMARY")"
if [[ "$SELECTION_MODE" == "Auto select" ]]; then
  SELECTED_INDEXES=("${DEFAULT_SELECTED_INDEXES[@]}")
else
  mapfile -t SELECTED_INDEXES < <(choose_manual_indexes "$HOST_ARCH")
fi

if [[ "${#SELECTED_INDEXES[@]}" -eq 0 ]]; then
  echo "Choose at least one Chummer app." >&2
  exit 1
fi

INSTALL_SCOPE="$(choose_install_scope)"
INSTALL_MODE="${INSTALL_SCOPE%%:*}"
INSTALL_ROOT="${INSTALL_SCOPE#*:}"
SHORTCUT_MODE="$(choose_shortcut_mode)"
OPEN_SELECTED_AFTER_INSTALL="$(choose_open_after_install)"

echo "Selected apps:"
for idx in "${SELECTED_INDEXES[@]}"; do
  echo " - ${SHORT_LABELS[$idx]}"
done
echo "Install destination: ${INSTALL_ROOT}"
echo "Current Linux architecture: $(host_arch_label "$HOST_ARCH")"
case "$SHORTCUT_MODE" in
  desktop) echo "Quick access: Desktop links" ;;
  both) echo "Quick access: Applications menu + Desktop links" ;;
  *) echo "Quick access: Applications menu only" ;;
esac
if [[ "$OPEN_SELECTED_AFTER_INSTALL" == "1" ]]; then
  echo "Finish behavior: open the selected apps when installation completes"
else
  echo "Finish behavior: finish without opening the selected apps"
fi

DOWNLOAD_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/chummer-linux-setup.XXXXXX")"
INSTALLED_PATHS=()
INSTALLED_ARTIFACT_INDEXES=()
INSTALL_WARNINGS=()
LINKED_CONFIRMED_COUNT=0

for idx in "${SELECTED_INDEXES[@]}"; do
  install_artifact "$idx" "$DOWNLOAD_ROOT" "$INSTALL_ROOT" "$INSTALL_MODE" "$SHORTCUT_MODE"
done

echo
echo "Installed Linux desktop builds:"
for target_dir in "${INSTALLED_PATHS[@]}"; do
  echo " - ${target_dir}"
done
if [[ "$OPEN_SELECTED_AFTER_INSTALL" == "1" ]]; then
  echo "Opening the selected Linux desktop builds..."
fi
for install_idx in "${!INSTALLED_PATHS[@]}"; do
  launch_installed_app "$install_idx"
done

advance_progress "Finishing Chummer Setup"
echo
echo "Confirmed linked installs: ${LINKED_CONFIRMED_COUNT} / ${#INSTALLED_PATHS[@]}"
echo "Prepared first-open account linking: ${LINKED_CONFIRMED_COUNT} / ${#INSTALLED_PATHS[@]}"
if [[ "${LINKED_CONFIRMED_COUNT}" -eq "${#INSTALLED_PATHS[@]}" ]]; then
  echo "The selected Chummer app or apps were installed and setup staged account linking for first open."
  echo "When you open them, they should attach to this account without asking you to copy a claim code from the website."
else
  echo "The selected Chummer app or apps were installed, but setup could not pre-stage account linking for every app."
  echo "If Installs does not show them after first open, rerun the current guided installer."
fi
if [[ "${#INSTALL_WARNINGS[@]}" -gt 0 ]]; then
  echo
  echo "Setup notes:"
  for warning in "${INSTALL_WARNINGS[@]}"; do
    echo " - ${warning}"
  done
fi
echo "Installs: ${ACCOUNT_URL}"
echo "Downloads shelf: ${DOWNLOADS_URL}"
echo "Help: ${HELP_URL}"
""";

        return template
            .Replace("__PUBLIC_BASE_URL__", SingleQuoteShellLiteral(publicBaseUrl), StringComparison.Ordinal)
            .Replace("__ACCOUNT_URL__", SingleQuoteShellLiteral(accountUrl), StringComparison.Ordinal)
            .Replace("__DOWNLOADS_URL__", SingleQuoteShellLiteral(downloadsUrl), StringComparison.Ordinal)
            .Replace("__HELP_URL__", SingleQuoteShellLiteral(helpUrl), StringComparison.Ordinal)
            .Replace("__ARTIFACT_BLOCK__", artifactBlock.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    private static string SingleQuoteShellValue(string value)
        => $"'{SingleQuoteShellLiteral(value)}'";

    private static string SingleQuoteShellLiteral(string value)
        => value.Replace("'", "'\"'\"'", StringComparison.Ordinal);

    internal sealed record MacInstallBootstrapArtifact(
        string ArtifactId,
        string HeadId,
        string Title,
        string ShortLabel,
        string DownloadUrl,
        string ClaimCode,
        string? Sha256,
        string DmgName,
        string? Architecture,
        bool LaunchAfterInstall);

    internal sealed record GuidedBootstrapArtifact(
        string ArtifactId,
        string HeadId,
        string Title,
        string ShortLabel,
        string DownloadUrl,
        string ClaimUrl,
        string? Sha256,
        string PackageName,
        string? Architecture,
        bool LaunchAfterInstall,
        string InstallFolderName,
        string ExecutableName,
        string LauncherName,
        string DesktopEntryName);
}
