#!/usr/bin/env python3
from __future__ import annotations

import os
import re
import sys
from base64 import a85decode, b32decode, b64decode, b85decode
from binascii import Error as BinasciiError
from html import unescape
from pathlib import Path
from typing import Callable
from urllib.parse import unquote
from zlib import decompress, error as ZlibError

import chummer_yaml as yaml


PACKAGE_ID = "next90-m111-hub-support-concierge"
FRONTIER_ID = 2746902416
MILESTONE_ID = 111
LANDED_COMMIT = "3fb14923"
COMPLETION_ACTION = "verify_closed_package_only"
OWNED_SURFACES = [
    "install_aware_support_concierge",
    "release_concierge:hub",
    "public_concierge_wrapper:hub",
]
DESIGN_OWNED_SURFACES = OWNED_SURFACES
ALLOWED_PATHS = ["Chummer.Run.Api", "scripts", "tests"]
FORBIDDEN_PROOF_MARKERS = [
    "TASK_LOCAL_TELEMETRY",
    "ACTIVE_RUN_HANDOFF",
    "/var/lib/codex-fleet",
    "active-run helper",
    "active-run helper command",
    "active-run helper commands",
    "operator telemetry",
    "operator/OODA loop",
    "run_ooda_design_supervisor_until_quiet",
    "ooda_design_supervisor.py",
    "supervisor status",
    "status query",
    "status_query_supported",
    "polling_disabled",
    "task-local telemetry",
    "shard runtime handoff",
    "first_commands",
    "frontier_briefs",
    "successor frontier detail",
    "assigned successor queue package",
    "execution rules inside this run",
]

DEFAULT_ROOT = Path(__file__).resolve().parents[1]
ROOT = Path(os.environ.get("CHUMMER_SUPPORT_CONCIERGE_ROOT", DEFAULT_ROOT))
QUEUE_STAGING_PATH = Path(
    os.environ.get(
        "CHUMMER_SUPPORT_CONCIERGE_QUEUE_STAGING",
        "/docker/fleet/.codex-studio/published/NEXT_90_DAY_QUEUE_STAGING.generated.yaml",
    )
)
DESIGN_QUEUE_STAGING_PATH = Path(
    os.environ.get(
        "CHUMMER_SUPPORT_CONCIERGE_DESIGN_QUEUE_STAGING",
        "/docker/chummercomplete/chummer-design/products/chummer/NEXT_90_DAY_QUEUE_STAGING.generated.yaml",
    )
)
SUCCESSOR_REGISTRY_PATH = Path(
    os.environ.get(
        "CHUMMER_SUPPORT_CONCIERGE_SUCCESSOR_REGISTRY",
        "/docker/chummercomplete/chummer-design/products/chummer/NEXT_90_DAY_PRODUCT_ADVANCE_REGISTRY.yaml",
    )
)

SOURCE_MARKERS: dict[str, list[str]] = {
    "Chummer.Run.Api/Services/Support/SupportConciergePacketService.cs": [
        f'private const string PackageId = "{PACKAGE_ID}";',
        f"private const int MilestoneId = {MILESTONE_ID};",
        f"private const long FrontierId = {FRONTIER_ID};",
        'ContractName: "chummer6-hub.install_aware_support_concierge.v1"',
        "InstalledBuildTruth: installedTruth",
        "ReleaseTruth: releaseTruth",
        "SupportCaseTruth: supportTruth",
        "SupportClosure: new SupportClosureConciergePacket(",
        "ReleaseExplainer: new ReleaseExplainerConciergePacket(",
        "ClosureReadiness: closureReadiness",
        "InstalledToReleaseDelta: installedToReleaseDelta",
        "IsInstallAware: HasInstalledBuildTruth(installedTruth) && supportCaseTruthPresent",
        "BuildClosureReadiness(",
        "BuildInstalledToReleaseDelta(",
        "BuildChannelAgreement(supportChannel, supportCase.FixedChannel, manifest.Channel)",
        "private static bool BuildChannelAgreement(string? installedChannel, string? fixedChannel, string manifestChannel)",
        "string releaseChannel = Normalize(fixedChannel) ?? manifestChannel",
        "private static bool HasInstalledBuildTruth(InstallAwareBuildTruth installedTruth)",
        "private static bool HasConcreteInstalledValue(string? value)",
        "&& HasConcreteInstalledReceiptId(installedTruth.InstalledBuildReceiptId)",
        "private static bool HasConcreteInstalledReceiptId(string? receiptId)",
        "string.Equals(normalized, \"pending\", StringComparison.OrdinalIgnoreCase)",
        "string.Equals(normalized, \"n/a\", StringComparison.OrdinalIgnoreCase)",
        "string.Equals(normalized, \"none\", StringComparison.OrdinalIgnoreCase)",
        'normalized.StartsWith("missing-", StringComparison.OrdinalIgnoreCase)',
        "PublicTrustWrapper: new PublicConciergeTrustWrapper(",
        "FirstPartyOnlyTruth: true",
        "Installed build receipt:",
        "ChannelAgreesWithInstalledBuild: channelAgrees",
        "support_case+claimed_install",
        '"/api/v1/support/cases/{Uri.EscapeDataString(supportCase.CaseId)}/concierge"',
        '"/api/v1/install-linking/continuation/support"',
        '"/contact"',
        'route.StartsWith("/contact", StringComparison.OrdinalIgnoreCase)',
        "public sealed record InstallAwareSupportConciergePacket(",
        "public sealed record InstallAwareBuildTruth(",
        "public sealed record InstallAwareReleaseTruth(",
        "public sealed record SupportCaseConciergeTruth(",
        "public sealed record SupportClosureReadiness(",
        "public sealed record InstalledToReleaseDelta(",
    ],
    "Chummer.Run.Api/Controllers/SupportCasesController.cs": [
        "private readonly SupportConciergePacketService _supportConciergePackets;",
        '[HttpGet("{caseId}/concierge")]',
        "[ProducesResponseType<InstallAwareSupportConciergePacket>(StatusCodes.Status200OK)]",
        "_supportConciergePackets.Build(item, installLinking)",
        "_installLinking.GetSummary(user.UserId, subject.SubjectId)",
    ],
    "Chummer.Run.Api/ServiceCollectionBoundedContextExtensions.cs": [
        "services.AddSingleton<SupportConciergePacketService>();",
    ],
    "tests/RunServicesVerification/SupportCrashVerification.cs": [
        "SupportConciergePacketService conciergePackets",
        "InstallAwareSupportConciergePacket conciergePacket = conciergePackets.Build(",
        'VerificationAssert.Equal("chummer6-hub.install_aware_support_concierge.v1"',
        'VerificationAssert.Equal("next90-m111-hub-support-concierge"',
        "conciergePacket.IsInstallAware",
        "conciergePacket.InstalledBuildTruth.InstalledBuildReceiptId",
        "conciergePacket.ReleaseTruth.CurrentArtifactId",
        "conciergePacket.SupportClosure.ClosureReadiness.ReporterCanClose",
        "conciergePacket.ReleaseExplainer.InstalledToReleaseDelta.VersionChanges",
        "conciergePacket.ReleaseExplainer.InstalledToReleaseDelta.ArtifactMatchesInstalledDevice",
        "conciergePacket.ReleaseExplainer.CorrectnessBasis.Contains",
        "conciergePacket.PublicTrustWrapper.FirstPartyOnlyTruth",
        "installBackedPacket.IsInstallAware",
        "receipt-claimed-install-only",
        "receiptlessInstallPacket.IsInstallAware",
        "claimed install tuple fields as install-aware truth without an installed-build receipt id",
        "receiptlessInstallPacket.SupportClosure.ClosureReadiness.InstalledBuildComplete",
        "placeholderReceiptPacket.IsInstallAware",
        "placeholder installed-build receipt ids",
        "crossChannelPacket.ReleaseTruth.ChannelAgreesWithInstalledBuild",
        "installed channel and release channel do not agree",
        "unlinkedPacket.IsInstallAware",
        "unknown labels or manifest fallback",
        "unlinkedPacket.ReleaseTruth.ChannelAgreesWithInstalledBuild",
        "installed build truth is incomplete",
    ],
    "scripts/materialize_hub_local_release_proof.py": [
        f'"package_id": "{PACKAGE_ID}"',
        f'"frontier_id": {FRONTIER_ID}',
        '"status": "complete"',
        f'"landed_commit": "{LANDED_COMMIT}"',
        f'"completion_action": "{COMPLETION_ACTION}"',
        "future shards must verify the authenticated concierge packet route",
        '"install_aware_support_concierge"',
        '"release_concierge:hub"',
        '"/api/v1/support/cases/{caseId}/concierge"',
        '"/downloads/install/{artifactId}"',
    ],
    "scripts/ai/verify.sh": [
        "python3 scripts/verify_install_aware_support_concierge.py",
        "python3 -m unittest tests/test_install_aware_support_concierge.py",
    ],
}


def main() -> int:
    missing: list[str] = []
    for relative_path, markers in SOURCE_MARKERS.items():
        path = ROOT / relative_path
        if not path.is_file():
            missing.append(f"missing file: {relative_path}")
            continue
        text = path.read_text(encoding="utf-8")
        for marker in markers:
            if marker not in text:
                missing.append(f"{relative_path}: missing marker {marker!r}")

    verify_queue_authority(
        missing,
        QUEUE_STAGING_PATH,
        "Fleet queue",
        expected_title="Emit install-aware release, support, and public concierge packets from installed-build truth",
        expected_task="Compile support closure and release explainer packets, plus public trust wrapper flows with first-party fallbacks, from installed build, channel, and support-case truth.",
        expected_owned_surfaces=OWNED_SURFACES,
    )
    verify_queue_authority(
        missing,
        DESIGN_QUEUE_STAGING_PATH,
        "design queue",
        expected_title="Emit install-aware release, support, and public concierge packets from installed-build truth",
        expected_task="Compile support closure and release explainer packets, plus public trust wrapper flows with first-party fallbacks, from installed build, channel, and support-case truth.",
        expected_owned_surfaces=DESIGN_OWNED_SURFACES,
    )
    verify_successor_registry(missing, SUCCESSOR_REGISTRY_PATH)

    if missing:
        for item in missing:
            print(item, file=sys.stderr)
        return 1

    print("install-aware support concierge proof passed")
    return 0


def verify_queue_authority(
    missing: list[str],
    path: Path,
    label: str,
    *,
    expected_title: str,
    expected_task: str,
    expected_owned_surfaces: list[str],
) -> None:
    if not path.is_file():
        missing.append(f"{label} is missing: {path}")
        return
    payload = load_queue_payload(path)
    if isinstance(payload, list):
        payload = {"items": payload}
    items = payload.get("items")
    if not isinstance(items, list):
        missing.append(f"{label} items must be a list: {path}")
        return
    matches = [item for item in items if isinstance(item, dict) and item.get("package_id") == PACKAGE_ID]
    if len(matches) != 1:
        missing.append(f"{label} must contain exactly one {PACKAGE_ID} row: {path}")
        return
    item = matches[0]
    expected = {
        "repo": "chummer6-hub",
        "milestone_id": MILESTONE_ID,
        "wave": "W9",
        "title": expected_title,
        "task": expected_task,
    }
    for key, value in expected.items():
        if item.get(key) != value:
            missing.append(f"{label} {PACKAGE_ID} {key} must be {value!r}: {path}")
    if "frontier_id" in item and item.get("frontier_id") != FRONTIER_ID:
        missing.append(f"{label} {PACKAGE_ID} frontier_id must be {FRONTIER_ID}: {path}")
    if item.get("status") != "complete":
        missing.append(f"{label} {PACKAGE_ID} status must be 'complete': {path}")
    if item.get("landed_commit") != LANDED_COMMIT:
        missing.append(f"{label} {PACKAGE_ID} landed_commit must be {LANDED_COMMIT!r}: {path}")
    if item.get("completion_action") != COMPLETION_ACTION:
        missing.append(f"{label} {PACKAGE_ID} completion_action must be {COMPLETION_ACTION!r}: {path}")
    do_not_reopen_reason = str(item.get("do_not_reopen_reason") or "")
    if "do not reopen" not in do_not_reopen_reason.lower() and "future shards must verify" not in do_not_reopen_reason.lower():
        missing.append(f"{label} {PACKAGE_ID} do_not_reopen_reason must tell future shards to verify instead of reopening: {path}")
    if item.get("allowed_paths") != ALLOWED_PATHS:
        missing.append(f"{label} {PACKAGE_ID} allowed_paths drifted: {path}")
    if item.get("owned_surfaces") != expected_owned_surfaces:
        missing.append(f"{label} {PACKAGE_ID} owned_surfaces drifted: {path}")
    verify_no_forbidden_proof_markers(missing, item, f"{label} {PACKAGE_ID}")


def verify_successor_registry(missing: list[str], path: Path) -> None:
    if not path.is_file():
        missing.append(f"successor registry is missing: {path}")
        return
    payload = yaml.safe_load(path.read_text(encoding="utf-8")) or {}
    milestones = payload.get("milestones")
    if not isinstance(milestones, list):
        missing.append(f"successor registry milestones must be a list: {path}")
        return
    matches = [item for item in milestones if isinstance(item, dict) and item.get("id") == MILESTONE_ID]
    if len(matches) != 1:
        missing.append(f"successor registry must contain exactly one milestone {MILESTONE_ID}: {path}")
        return
    milestone = matches[0]
    if milestone.get("title") != "Install-aware release, support, and public concierge":
        missing.append(f"successor registry milestone {MILESTONE_ID} title drifted: {path}")
    tasks = milestone.get("work_tasks")
    if not isinstance(tasks, list):
        missing.append(f"successor registry milestone {MILESTONE_ID} work_tasks must be a list: {path}")
        return
    task_matches = [
        item
        for item in tasks
        if isinstance(item, dict)
        and item.get("id") == 111.1
        and item.get("owner") == "chummer6-hub"
    ]
    if len(task_matches) != 1:
        missing.append(f"successor registry must contain exactly one chummer6-hub work task 111.1: {path}")
        return
    title = str(task_matches[0].get("title") or "")
    if "Emit install-aware support and release concierge packets" not in title:
        missing.append(f"successor registry task 111.1 title drifted: {path}")
    verify_no_forbidden_proof_markers(missing, task_matches[0], "successor registry task 111.1")


def verify_no_forbidden_proof_markers(missing: list[str], value: object, label: str) -> None:
    for marker in forbidden_markers_in_value(value):
        missing.append(f"{label} has forbidden active-run proof marker: {marker}")


def forbidden_markers_in_value(value: object) -> list[str]:
    if isinstance(value, dict):
        markers: list[str] = []
        for child in value.values():
            markers.extend(forbidden_markers_in_value(child))
        return sorted(set(markers), key=str.casefold)
    if isinstance(value, list):
        markers = []
        for child in value:
            markers.extend(forbidden_markers_in_value(child))
        return sorted(set(markers), key=str.casefold)
    if isinstance(value, str):
        return forbidden_markers_in_text(value)
    return []


def forbidden_markers_in_text(value: str) -> list[str]:
    matches: list[str] = []
    for decoded in decoded_marker_texts(value):
        folded = decoded.casefold()
        normalized = normalize_marker_text(decoded)
        for marker in FORBIDDEN_PROOF_MARKERS:
            marker_folded = marker.casefold()
            if marker_folded in folded or normalize_marker_text(marker) in normalized:
                matches.append(marker)
    return sorted(set(matches), key=str.casefold)


def decoded_marker_texts(value: str) -> list[str]:
    candidates = [value, unescape(value), unquote(value)]
    for text in list(candidates):
        compact = re.sub(r"\s+", "", text)
        if len(compact) < 12:
            continue
        for decoder in (decode_base64_bytes, decode_base32_bytes, decode_base85_bytes, decode_ascii85_bytes):
            decoded = decoder(compact)
            if decoded is not None:
                decoded_text = bytes_to_marker_text(decoded)
                if decoded_text is not None:
                    candidates.append(decoded_text)
                decompressed_text = decompress_marker_bytes(decoded)
                if decompressed_text is not None:
                    candidates.append(decompressed_text)
    return candidates


def decode_base64_bytes(value: str) -> bytes | None:
    padded = value + ("=" * (-len(value) % 4))
    return decode_bytes(lambda: b64decode(padded, validate=True))


def decode_base32_bytes(value: str) -> bytes | None:
    padded = value + ("=" * (-len(value) % 8))
    return decode_bytes(lambda: b32decode(padded, casefold=True))


def decode_base85_bytes(value: str) -> bytes | None:
    return decode_bytes(lambda: b85decode(value))


def decode_ascii85_bytes(value: str) -> bytes | None:
    return decode_bytes(lambda: a85decode(value))


def decode_bytes(factory: Callable[[], bytes]) -> bytes | None:
    try:
        return factory()
    except (BinasciiError, ValueError):
        return None


def bytes_to_marker_text(value: bytes) -> str | None:
    try:
        text = value.decode("utf-8")
    except UnicodeDecodeError:
        return None
    return text if is_plausible_marker_text(text) else None


def decompress_marker_bytes(value: bytes) -> str | None:
    try:
        decoded = decompress(value)
    except ZlibError:
        return None
    return bytes_to_marker_text(decoded)


def load_queue_payload(path: Path) -> dict:
    """Load queue payload while tolerating legacy malformed top-level formatting."""
    raw = path.read_text(encoding="utf-8")
    try:
        payload = yaml.safe_load(raw) or {}
        if isinstance(payload, dict):
            return payload
        if isinstance(payload, list):
            return {"items": payload}
    except yaml.YAMLError:
        try:
            normalized = normalize_legacy_queue_payload(raw)
            payload = yaml.safe_load(normalized) or {}
        except yaml.YAMLError:
            marker = raw.find("items:")
            if marker < 0:
                raise
            normalized = normalize_legacy_queue_payload(raw[marker:])
            payload = yaml.safe_load(normalized) or {}
        if isinstance(payload, dict):
            return payload
        raise
    return {}


def normalize_legacy_queue_payload(raw: str) -> str:
    """Normalize legacy malformed queue YAML by joining wrapped plain lines.

    The generated queue staging files have occasional wrapped plain scalars that are not valid
    YAML (eg. long proof rows split across multiple lines). This helper merges those wrapped
    continuations so strict YAML parsing can proceed without mutating source files.
    """
    marker = raw.find("items:")
    if marker >= 0:
        raw = raw[marker:]

    def is_key_line(candidate: str) -> bool:
        text = candidate.lstrip()
        if not text or text.startswith(("-", "?")):
            return False
        if ":" not in text:
            return False
        key, _, _ = text.partition(":")
        return bool(key) and " " not in key and "\t" not in key

    lines = raw.splitlines()
    normalized: list[str] = []
    for line in lines:
        stripped = line.strip()
        if not stripped:
            normalized.append("")
            continue
        if (
            normalized
            and line.startswith(" ")
            and not line.lstrip().startswith("-")
            and not is_key_line(line)
            and not line.strip().startswith("?")
        ):
            normalized[-1] = f"{normalized[-1]} {line.strip()}"
        else:
            normalized.append(line)
    return "\n".join(normalized) + "\n"


def is_plausible_marker_text(value: str) -> bool:
    if not value:
        return False
    printable = sum(1 for ch in value if ch.isprintable() or ch.isspace())
    return printable / len(value) > 0.9


def normalize_marker_text(value: str) -> str:
    return re.sub(r"[^a-z0-9]+", " ", value.casefold()).strip()


if __name__ == "__main__":
    raise SystemExit(main())
