from __future__ import annotations

import base64
import io
import importlib.util
import json
from copy import deepcopy
from email.message import Message
from pathlib import Path
from urllib.error import HTTPError

import pytest


SCRIPT_PATH = Path(__file__).resolve().parents[1] / "scripts" / "verify_live_release_convergence.py"
AUTHORITY_SNAPSHOT_SHA256 = "d" * 64
MANIFEST_ROUTES = [
    ("/downloads/releases.json", "downloads"),
    ("/downloads/RELEASE_CHANNEL.generated.json", "artifacts"),
    ("/downloads/g/manifest-generation/releases.json", "downloads"),
    ("/downloads/g/manifest-generation/RELEASE_CHANNEL.generated.json", "artifacts"),
]


def load_module():
    spec = importlib.util.spec_from_file_location("verify_live_release_convergence", SCRIPT_PATH)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def projection(**overrides):
    payload = {
        "contractName": "chummer.release-truth-projection/v1",
        "releaseVersion": "6.2.0",
        "channel": "public_stable",
        "releaseStatus": "published",
        "rolloutState": "public_stable",
        "supportabilityState": "gold_supported",
        "availablePlatforms": ["linux", "windows"],
        "primaryHeadByPlatform": {"linux": "avalonia", "windows": "avalonia"},
        "artifactCount": 2,
        "downloadAccessPosture": "open_public",
        "knownIssueSummary": "No blocking issue is published.",
        "manifestSha256": "a" * 64,
        "registryCommit": "b" * 40,
        "releaseDecisionStatus": "stable_ready",
        "releaseDecisionSha256": "c" * 64,
        "releaseScopeDecisionSha256": "e" * 64,
        "artifactHandoff": None,
    }
    payload.update(overrides)
    return payload


def encode_header(payload) -> str:
    raw = json.dumps(payload, separators=(",", ":")).encode()
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


@pytest.fixture(params=MANIFEST_ROUTES)
def handoff_manifest(request):
    route, collection = request.param
    current = projection(
        channel="preview",
        rolloutState="preview_only",
        supportabilityState="preview_supported",
        availablePlatforms=["windows"],
        primaryHeadByPlatform={"windows": "avalonia"},
        artifactCount=1,
        releaseDecisionStatus="preview_ready",
    )
    handoff = {
        "contractName": "chummer.public-preview-byte-handoff/v1",
        "status": "approved_public_preview_bytes",
        "sourcePublicationState": "preview",
        "releaseScopeDecisionSha256": current["releaseScopeDecisionSha256"],
        "releaseVersion": current["releaseVersion"],
        "channel": current["channel"],
        "artifactId": "fixture-installer",
        "head": "avalonia",
        "platform": "windows",
        "rid": "win-x64",
        "arch": "x64",
        "sha256": "f" * 64,
        "sizeBytes": 1234,
        "artifactAccessClass": "open_public",
        "signingRequirement": "preview_unsigned_allowed",
        # Manifest, bytes and installer routes deliberately have distinct bases.
        "downloadUrl": "/downloads/g/byte-generation/files/setup.exe",
        "publicInstallRoute": "/downloads/install/fixture-installer",
    }
    current["artifactHandoff"] = handoff
    row = {
        field: handoff[field] for field in (
            "artifactId", "head", "platform", "rid", "arch", "sha256",
            "sizeBytes", "downloadUrl", "releaseVersion", "channel",
        )
    }
    row.update(
        id=handoff["artifactId"],
        version=current["releaseVersion"],
        channelId=current["channel"],
        installAccessClass="open_public",
        kind="installer",
    )
    if collection == "downloads":
        row.update(platformId="windows-x64", url=handoff["downloadUrl"])
    payload = {
        "version": current["releaseVersion"],
        "channel": current["channel"],
        collection: [row],
        "releaseTruth": current,
    }
    return route, collection, current, payload


def extract_handoff_manifest(module, manifest, *, body=None):
    route, _, current, payload = manifest
    return module.extract_route_projection(
        route=route,
        headers={module.PROJECTION_HEADER: encode_header(current)},
        body=json.dumps(payload).encode() if body is None else body,
        content_type="application/json",
    )


def test_native_handoff_matches_exact_row(handoff_manifest) -> None:
    module = load_module()
    assert extract_handoff_manifest(module, handoff_manifest) == handoff_manifest[2]


@pytest.mark.parametrize("aliases", [
    ("artifactId", "id"),
    ("downloadUrl", "url"),
    ("head", "headId"),
    ("releaseVersion", "version"),
    ("channel", "channelId"),
])
@pytest.mark.parametrize("use_alternate", [False, True])
def test_native_handoff_accepts_canonical_and_compatibility_aliases(
    handoff_manifest, aliases, use_alternate,
) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    row = payload[collection][0]
    value = row[aliases[0]]
    for alias in aliases:
        row.pop(alias, None)
    row[aliases[int(use_alternate)]] = value
    assert extract_handoff_manifest(module, handoff_manifest) == current


@pytest.mark.parametrize(("field", "aliases", "changed"), [
    ("sha256", ("sha256",), "0" * 64),
    ("sizeBytes", ("sizeBytes",), 1235),
    ("artifactId", ("artifactId", "id"), "unrelated-installer"),
    ("downloadUrl", ("downloadUrl", "url"), "/downloads/files/unrelated.exe"),
    ("rid", ("rid",), "win-arm64"),
    ("arch", ("arch",), "arm64"),
    ("head", ("head", "headId"), "legacy"),
    ("platform", ("platform", "platformId"), "linux"),
    ("releaseVersion", ("releaseVersion", "version"), "6.1.0"),
    ("channel", ("channel", "channelId"), "public_stable"),
    ("artifactAccessClass", ("installAccessClass",), "account_required"),
])
def test_native_handoff_rejects_individual_row_drift(
    handoff_manifest, field, aliases, changed,
) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    row = payload[collection][0]
    for alias in aliases:
        if alias in row:
            row[alias] = changed
    with pytest.raises(module.ConvergenceError, match=field):
        extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize("field", [
    "signingRequirement", "sourcePublicationState",
    "releaseScopeDecisionSha256", "publicInstallRoute",
])
@pytest.mark.parametrize("state", ["matching", "drift", "wrong_type"])
def test_native_handoff_checks_optional_native_claims(handoff_manifest, field, state) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    row = payload[collection][0]
    row[field] = current["artifactHandoff"][field]
    if state == "matching":
        assert extract_handoff_manifest(module, handoff_manifest) == current
    else:
        row[field] = "unrelated" if state == "drift" else None
        with pytest.raises(module.ConvergenceError, match=field):
            extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize("aliases", [
    ("artifactId", "id"), ("downloadUrl", "url"), ("head", "headId"),
    ("releaseVersion", "version"), ("channel", "channelId"),
    ("installAccessClass", "artifactAccessClass"),
])
@pytest.mark.parametrize("conflicting_alias", [0, 1])
def test_native_handoff_rejects_conflicting_aliases(
    handoff_manifest, aliases, conflicting_alias,
) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    row = payload[collection][0]
    row[aliases[1]] = row[aliases[0]]
    row[aliases[conflicting_alias]] = "unrelated"
    with pytest.raises(module.ConvergenceError, match="contradictory .* aliases"):
        extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize(("field", "value"), [
    ("artifactId", None), ("id", []), ("head", 1), ("headId", False),
    ("rid", {}), ("arch", " x64"), ("sha256", "F" * 64),
    ("sha256", None), ("sha256", "too-short"),
    ("downloadUrl", None), ("url", []),
    ("releaseVersion", 6.2), ("version", None),
    ("channel", False), ("channelId", {}),
    ("installAccessClass", None), ("artifactAccessClass", []),
    ("platform", None), ("platformId", []),
    ("sizeBytes", True), ("sizeBytes", 1234.0), ("sizeBytes", "1234"),
    ("sizeBytes", None), ("sizeBytes", 0), ("sizeBytes", -1),
])
def test_native_handoff_rejects_invalid_row_field_types(handoff_manifest, field, value) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    payload[collection][0][field] = value
    with pytest.raises(module.ConvergenceError, match=field):
        extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize("aliases", [
    ("artifactId", "id"), ("downloadUrl", "url"), ("head", "headId"),
    ("rid",), ("arch",), ("sha256",), ("sizeBytes",),
    ("releaseVersion", "version"), ("channel", "channelId"),
    ("installAccessClass", "artifactAccessClass"), ("platform", "platformId"),
])
def test_native_handoff_rejects_missing_row_fields(handoff_manifest, aliases) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    for alias in aliases:
        payload[collection][0].pop(alias, None)
    with pytest.raises(module.ConvergenceError, match=aliases[0]):
        extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize("field", [
    "sha256", "sizeBytes", "artifactId", "id", "downloadUrl", "url",
    "headId", "version", "channelId",
])
@pytest.mark.parametrize("conflicting", [False, True])
def test_native_handoff_rejects_duplicate_json_properties(
    handoff_manifest, field, conflicting,
) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    payload[collection][0].update(
        url=payload[collection][0]["downloadUrl"], headId=payload[collection][0]["head"]
    )
    value = payload[collection][0][field]
    member = json.dumps(field) + ": " + json.dumps(value)
    duplicate = json.dumps(field) + ": " + json.dumps(None if conflicting else value)
    body = json.dumps(payload).replace(member, member + ", " + duplicate, 1).encode()
    with pytest.raises(module.ConvergenceError, match="duplicate JSON property"):
        extract_handoff_manifest(module, handoff_manifest, body=body)


@pytest.mark.parametrize("change", [
    "missing_collection", "wrong_collection", "missing_row", "extra_row",
    "duplicate_row", "duplicate_id_different_bytes", "wrong_collection_type", "wrong_row_type",
    "projection_only", "contradictory_second_collection",
])
def test_native_handoff_requires_exactly_one_actual_row(handoff_manifest, change) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    row = payload[collection][0]
    other_collection = "artifacts" if collection == "downloads" else "downloads"
    if change == "missing_collection":
        payload.pop(collection)
    elif change == "wrong_collection":
        payload[other_collection] = payload.pop(collection)
    elif change == "missing_row":
        payload[collection] = []
    elif change == "extra_row":
        payload[collection].append(dict(row, id="extra", artifactId="extra"))
    elif change in {"duplicate_row", "duplicate_id_different_bytes"}:
        duplicate = dict(row)
        if change == "duplicate_id_different_bytes":
            duplicate["sha256"] = "0" * 64
        payload[collection].append(duplicate)
        current["artifactCount"] = 2
    elif change == "wrong_collection_type":
        payload[collection] = {}
    elif change == "wrong_row_type":
        payload[collection] = [None]
    elif change == "projection_only":
        payload.clear()
        payload.update(current)
    else:
        payload[other_collection] = [dict(row, sha256="0" * 64)]
    with pytest.raises(module.ConvergenceError):
        extract_handoff_manifest(module, handoff_manifest)


def test_native_handoff_requires_all_fields_on_the_same_row(handoff_manifest) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    row = payload[collection][0]
    payload[collection].append(dict(row, id="other", artifactId="other"))
    row["sha256"] = "0" * 64
    current["artifactCount"] = 2
    with pytest.raises(module.ConvergenceError, match="artifactHandoff sha256"):
        extract_handoff_manifest(module, handoff_manifest)


def test_native_handoff_retains_historical_platform_id_authority(handoff_manifest) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    payload[collection][0].update(
        platformId="windows-x64", platform="Historical Linux desktop display label"
    )
    assert extract_handoff_manifest(module, handoff_manifest) == current


@pytest.mark.parametrize(("platform_id", "platform"), [
    ("windows-x64", "linux"),
    ("windows-arm64", "windows"),
    ("not-windows", "windows"),
    ("windows-x64", "win-arm64"),
])
def test_native_handoff_rejects_mismatched_machine_platforms(
    handoff_manifest, platform_id, platform,
) -> None:
    module = load_module()
    _, collection, _, payload = handoff_manifest
    payload[collection][0].update(platformId=platform_id, platform=platform)
    with pytest.raises(module.ConvergenceError, match="platform"):
        extract_handoff_manifest(module, handoff_manifest)


def test_native_handoff_still_checks_every_row_against_projection_scope(handoff_manifest) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    row = payload[collection][0]
    payload[collection].append(dict(
        row, id="outside-scope", artifactId="outside-scope", platform="linux", platformId="linux"
    ))
    current["artifactCount"] = 2
    with pytest.raises(module.ConvergenceError, match="availablePlatforms"):
        extract_handoff_manifest(module, handoff_manifest)


@pytest.mark.parametrize("empty", [False, True])
def test_native_manifest_allows_withheld_handoff(handoff_manifest, empty) -> None:
    module = load_module()
    _, collection, current, payload = handoff_manifest
    current["artifactHandoff"] = None
    if empty:
        current.update(
            artifactCount=0, availablePlatforms=[], primaryHeadByPlatform={},
            downloadAccessPosture="unavailable", releaseDecisionStatus="review_required",
        )
        payload[collection] = []
    assert extract_handoff_manifest(module, handoff_manifest) == current


@pytest.fixture(params=MANIFEST_ROUTES)
def native_manifest(request):
    route, collection = request.param
    current = projection()
    payload = {field: deepcopy(current[field]) for field in current if field != "contractName"}
    payload[collection] = [
        {
            "platform": platform,
            "head": "avalonia",
            "installAccessClass": "open_public",
            "releaseVersion": current["releaseVersion"],
            "channel": current["channel"],
            "releaseScopeDecisionSha256": current["releaseScopeDecisionSha256"],
        }
        for platform in current["availablePlatforms"]
    ]
    payload["releaseTruth"] = deepcopy(current)
    return route, collection, current, payload


def extract_native_manifest(
    module, manifest, *, body=None, content_type="application/json", require_body_projection=True,
):
    route, _, current, payload = manifest
    return module.extract_route_projection(
        route=route,
        headers={module.PROJECTION_HEADER: encode_header(current)},
        body=json.dumps(payload).encode() if body is None else body,
        content_type=content_type,
        require_body_projection=require_body_projection,
    )


@pytest.mark.parametrize("content_type", [
    "application/json", "Application/JSON; charset=utf-8",
    "application/vnd.chummer.manifest+json", "application/json-patch+json; charset=UTF-8",
])
def test_native_manifest_json_body_converges_with_authority(native_manifest, content_type) -> None:
    module = load_module()
    route, _, current, _ = native_manifest
    observed = extract_native_manifest(module, native_manifest, content_type=content_type)
    receipt = module.verify_route_projections(
        current,
        {route: observed},
        authority_snapshot_sha256=AUTHORITY_SNAPSHOT_SHA256,
        route_authority_snapshot_sha256={route: AUTHORITY_SNAPSHOT_SHA256},
    )
    assert receipt["status"] == "pass"
    assert receipt["releaseTruth"] == current


# All 16 authority fields, three manifest aliases and nine native row controls.
MANIFEST_CONTROLS = [
    ("manifest", "releaseVersion", "6.1.0", "releaseVersion"),
    ("manifest", "channel", "preview", "channel"),
    ("manifest", "releaseStatus", "withheld", "releaseStatus"),
    ("manifest", "rolloutState", "paused", "rolloutState"),
    ("manifest", "supportabilityState", "preview_supported", "supportabilityState"),
    ("manifest", "availablePlatforms", ["windows"], "availablePlatforms"),
    ("manifest", "primaryHeadByPlatform", {"linux": "legacy", "windows": "avalonia"},
     "primaryHeadByPlatform"),
    ("manifest", "artifactCount", 1, "artifactCount"),
    ("manifest", "downloadAccessPosture", "account_required", "downloadAccessPosture"),
    ("manifest", "knownIssueSummary", "Stale native summary.", "knownIssueSummary"),
    ("manifest", "manifestSha256", "f" * 64, "manifestSha256"),
    ("manifest", "registryCommit", "f" * 40, "registryCommit"),
    ("manifest", "releaseDecisionStatus", "preview_ready", "releaseDecisionStatus"),
    ("manifest", "releaseDecisionSha256", "f" * 64, "releaseDecisionSha256"),
    ("manifest", "releaseScopeDecisionSha256", "f" * 64, "releaseScopeDecisionSha256"),
    ("manifest", "artifactHandoff", {}, "artifactHandoff"),
    ("manifest", "version", "6.1.0", "releaseVersion"),
    ("manifest", "channelId", "preview", "channel"),
    ("manifest", "status", "withheld", "releaseStatus"),
    ("row", "platform", "windows", "availablePlatforms"),
    ("row", "head", "legacy", "primaryHeadByPlatform"),
    ("row", "installAccessClass", "account_required", "downloadAccessPosture"),
    ("rows", "count", None, "artifactCount"),
    ("row", "version", "6.1.0", "releaseVersion"),
    ("row", "channel", "preview", "channel"),
    ("row", "releaseScopeDecisionSha256", "f" * 64, "releaseScopeDecisionSha256"),
    ("row", "headId", "legacy", "head"),
    ("row", "artifactAccessClass", "account_required", "installAccessClass"),
]


@pytest.mark.parametrize(
    ("scope", "field", "value", "expected_field"), MANIFEST_CONTROLS,
    ids=[f"{scope}-{field}" for scope, field, _, _ in MANIFEST_CONTROLS],
)
def test_native_manifest_rejects_all_28_controls(
    native_manifest, scope, field, value, expected_field,
) -> None:
    module = load_module()
    _, collection, _, payload = native_manifest
    if scope == "manifest":
        payload[field] = value
    elif scope == "row":
        payload[collection][0][field] = value
    else:
        payload[collection].pop()
    with pytest.raises(module.ConvergenceError, match=expected_field):
        extract_native_manifest(module, native_manifest)


@pytest.mark.parametrize("content_type", [
    "", "text/plain", "text/html", "image/svg+xml", "application/octet-stream",
    "text/json", "application/notjson", "application/jsonp", "application/json-seq",
    "text/plain; application/json", "application/+json", "application/json/extra",
])
def test_native_manifest_rejects_unrecognized_content_type(native_manifest, content_type) -> None:
    module = load_module()
    with pytest.raises(module.ConvergenceError, match="JSON content type"):
        extract_native_manifest(module, native_manifest, content_type=content_type)


@pytest.mark.parametrize(("content_type", "body", "error"), [
    ("text/plain", b"Current release is available.", "JSON content type"),
    ("application/octet-stream", b"\xff", "JSON content type"),
    ("application/json", b"", "JSON is malformed"),
    ("application/json", b" \n", "JSON is malformed"),
    ("application/json", b"not JSON", "JSON is malformed"),
    ("application/json", b'{"releaseTruth":', "JSON is malformed"),
    ("application/json", b"\xff", "not UTF-8"),
    ("application/json", b"[]", "must be an object"),
    ("application/json", b"null", "must be an object"),
    ("application/json", b"true", "must be an object"),
    ("application/json", b"1", "must be an object"),
    ("application/json", b'"projection"', "must be an object"),
    ("application/json", b"{}", "missing embedded releaseTruth"),
])
def test_native_manifest_never_falls_back_to_headers(
    native_manifest, content_type, body, error,
) -> None:
    module = load_module()
    with pytest.raises(module.ConvergenceError, match=error):
        extract_native_manifest(module, native_manifest, content_type=content_type, body=body)


@pytest.mark.parametrize("empty_authority", [False, True])
@pytest.mark.parametrize("change", [
    "absent", "wrong_collection", "null", "object", "string", "bool", "number",
    "null_row", "array_row", "empty",
])
def test_native_manifest_requires_well_formed_native_collection(
    native_manifest, empty_authority, change,
) -> None:
    module = load_module()
    _, collection, current, payload = native_manifest
    if empty_authority:
        current.update(
            artifactCount=0, availablePlatforms=[], primaryHeadByPlatform={},
            downloadAccessPosture="unavailable", releaseDecisionStatus="review_required",
        )
        payload.update(deepcopy(current))
        payload.pop("contractName")
        payload["releaseTruth"] = deepcopy(current)
        payload[collection] = []
    replacements = {
        "null": None, "object": {}, "string": "rows", "bool": False, "number": 0,
        "null_row": [None], "array_row": [[]], "empty": [],
    }
    if change == "absent":
        payload.pop(collection)
    elif change == "wrong_collection":
        other = "artifacts" if collection == "downloads" else "downloads"
        payload[other] = payload.pop(collection)
    else:
        payload[collection] = replacements[change]
    if empty_authority and change == "empty":
        assert extract_native_manifest(module, native_manifest) == current
    else:
        with pytest.raises(module.ConvergenceError):
            extract_native_manifest(module, native_manifest)


@pytest.mark.parametrize("change", ["missing_projection", "projection_only", "header_only"])
def test_native_manifest_requires_body_projection_and_native_rows(native_manifest, change) -> None:
    module = load_module()
    _, _, current, payload = native_manifest
    body = None
    if change == "missing_projection":
        payload.pop("releaseTruth")
    elif change == "projection_only":
        body = json.dumps(current).encode()
    else:
        body = b""
    with pytest.raises(module.ConvergenceError):
        extract_native_manifest(
            module, native_manifest, body=body, require_body_projection=False,
        )


@pytest.mark.parametrize("suffix", ["/", "?fixture=1", "/?fixture=1"])
def test_native_manifest_path_variants_still_require_valid_body(native_manifest, suffix) -> None:
    module = load_module()
    route, collection, current, payload = native_manifest
    variant = route + suffix, collection, current, payload
    assert extract_native_manifest(module, variant) == current
    with pytest.raises(module.ConvergenceError, match="JSON is malformed"):
        extract_native_manifest(module, variant, body=b"", require_body_projection=False)


@pytest.mark.parametrize("conflicting", [False, True])
def test_native_manifest_preserves_duplicate_json_property_guard(native_manifest, conflicting) -> None:
    module = load_module()
    _, _, current, payload = native_manifest
    key = json.dumps("releaseScopeDecisionSha256") + ": "
    value = current["releaseScopeDecisionSha256"]
    member = key + json.dumps(value)
    duplicate = key + json.dumps("f" * 64 if conflicting else value)
    body = json.dumps(payload).replace(member, member + ", " + duplicate, 1).encode()
    with pytest.raises(module.ConvergenceError, match="duplicate JSON property"):
        extract_native_manifest(module, native_manifest, body=body)


@pytest.mark.parametrize("prefix", [
    "/downloads/install/", "/downloads/g/manifest-generation/install/",
])
@pytest.mark.parametrize("artifact_id", [
    "fixture-installer", "releases.json", "RELEASE_CHANNEL.generated.json",
])
def test_installer_head_retains_deliberate_header_only_projection(prefix, artifact_id) -> None:
    module = load_module()
    route = prefix + artifact_id
    current = projection()
    assert module._requires_header_only_head(route)
    assert not module._is_release_manifest_route(route)
    assert module.extract_route_projection(
        route=route,
        headers={module.PROJECTION_HEADER: encode_header(current)},
        body=b"",
        content_type="text/plain",
        require_body_projection=False,
    ) == current


def test_required_fields_and_matching_routes_pass() -> None:
    module = load_module()
    authority = projection()

    result = module.verify_route_projections(
        authority,
        {"/downloads": projection(), "/status": projection()},
        authority_snapshot_sha256=AUTHORITY_SNAPSHOT_SHA256,
        route_authority_snapshot_sha256={
            "/downloads": AUTHORITY_SNAPSHOT_SHA256,
            "/status": AUTHORITY_SNAPSHOT_SHA256,
        },
        generated_at_utc="2026-07-20T21:00:00Z",
    )

    assert result["status"] == "pass"
    assert result["contractName"] == "chummer.live-release-convergence/v1"
    assert result["contractVersion"] == 1
    assert result["mismatchCount"] == 0
    assert result["failureCount"] == 0
    assert result["generatedAtUtc"] == "2026-07-20T21:00:00Z"
    assert result["mismatches"] == []
    assert result["failures"] == []
    assert result["checkedRouteCount"] == 2
    assert result["comparedFields"] == list(module.REQUIRED_FIELDS)
    assert result["releaseTruth"]["contractName"] == "chummer.release-truth-projection/v1"
    assert result["authoritySnapshotSha256"] == AUTHORITY_SNAPSHOT_SHA256


def test_staged_probe_token_file_and_response_headers_are_private(tmp_path: Path) -> None:
    module = load_module()
    token_file = tmp_path / "probe-token"
    token_file.write_text("a" * 43 + "\n", encoding="ascii")
    token_file.chmod(0o600)

    assert module._read_staged_probe_token(token_file) == "a" * 43
    module._validate_staged_response_headers(
        "/downloads",
        {
            "Cache-Control": "private, no-store, max-age=0",
            "X-Robots-Tag": "noindex, nofollow",
            "Vary": module.STAGED_PROBE_HEADER,
        },
    )

    token_file.chmod(0o644)
    with pytest.raises(module.ConvergenceError, match="mode-0600"):
        module._read_staged_probe_token(token_file)
    with pytest.raises(module.ConvergenceError, match="no-store/noindex"):
        module._validate_staged_response_headers("/downloads", {})


def test_missing_required_field_fails_closed() -> None:
    module = load_module()
    incomplete = projection()
    incomplete.pop("releaseDecisionSha256")

    with pytest.raises(module.ConvergenceError, match="releaseDecisionSha256"):
        module.canonicalize_projection(incomplete, source="/status")


def test_contradictory_route_reports_exact_field() -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match=r"/status: rolloutState"):
        module.verify_route_projections(
            projection(),
            {"/downloads": projection(), "/status": projection(rolloutState="review_required")},
            authority_snapshot_sha256=AUTHORITY_SNAPSHOT_SHA256,
            route_authority_snapshot_sha256={
                "/downloads": AUTHORITY_SNAPSHOT_SHA256,
                "/status": AUTHORITY_SNAPSHOT_SHA256,
            },
        )


def test_contradictory_authority_snapshot_digest_is_rejected() -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match="authoritySnapshotSha256"):
        module.verify_route_projections(
            projection(),
            {"/downloads": projection(), "/status": projection()},
            authority_snapshot_sha256=AUTHORITY_SNAPSHOT_SHA256,
            route_authority_snapshot_sha256={
                "/downloads": AUTHORITY_SNAPSHOT_SHA256,
                "/status": "e" * 64,
            },
        )


def test_body_and_header_contradiction_is_rejected() -> None:
    module = load_module()
    header_projection = projection()
    body_projection = projection(artifactCount=3)
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(body_projection)
        + "</script>"
    ).encode()

    with pytest.raises(module.ConvergenceError, match="artifactCount"):
        module.extract_route_projection(
            route="/downloads",
            headers={module.PROJECTION_HEADER: encode_header(header_projection)},
            body=body,
            content_type="text/html",
        )


def test_withheld_projection_rejects_optimistic_rendered_copy() -> None:
    module = load_module()
    withheld = projection(
        availablePlatforms=[],
        primaryHeadByPlatform={},
        artifactCount=0,
        downloadAccessPosture="unavailable",
        releaseDecisionStatus="review_required",
    )
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(withheld)
        + "</script><main>Current builds are published and ready to download.</main>"
    ).encode()

    with pytest.raises(module.ConvergenceError, match="rendered release fields"):
        module.extract_route_projection(
            route="/now",
            headers={module.PROJECTION_HEADER: encode_header(withheld)},
            body=body,
            content_type="text/html",
        )


def test_available_projection_rejects_paused_rendered_copy() -> None:
    module = load_module()
    current = projection()
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(current)
        + "</script><main><h2>No build is available right now</h2></main>"
    ).encode()

    with pytest.raises(module.ConvergenceError, match="rendered release fields"):
        module.extract_route_projection(
            route="/downloads",
            headers={module.PROJECTION_HEADER: encode_header(current)},
            body=body,
            content_type="text/html",
        )


def test_availability_copy_inside_embedded_json_is_not_treated_as_visible() -> None:
    module = load_module()
    withheld = projection(
        availablePlatforms=[],
        primaryHeadByPlatform={},
        artifactCount=0,
        downloadAccessPosture="unavailable",
        releaseDecisionStatus="review_required",
        knownIssueSummary="Current builds are published and ready to download.",
    )
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(withheld)
        + "</script><main>Release review required.</main>"
    ).encode()

    assert module.extract_route_projection(
        route="/now",
        headers={module.PROJECTION_HEADER: encode_header(withheld)},
        body=body,
        content_type="text/html",
    ) == withheld


def test_preview_states_are_not_mistaken_for_review_states() -> None:
    module = load_module()
    preview = projection(
        channel="preview",
        rolloutState="preview",
        supportabilityState="preview_supported",
        releaseDecisionStatus="preview_ready",
    )

    assert module._availability_claims_allowed(preview) is True
    assert module._availability_claims_allowed(
        {**preview, "rolloutState": "review_required"}
    ) is False
    assert module._availability_claims_allowed(
        {**preview, "supportabilityState": "preview_review_required"}
    ) is False


def test_truthful_negative_installer_copy_is_not_treated_as_optimistic() -> None:
    module = load_module()
    withheld = projection(
        availablePlatforms=[],
        primaryHeadByPlatform={},
        artifactCount=0,
        downloadAccessPosture="unavailable",
        releaseDecisionStatus="review_required",
    )
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(withheld)
        + "</script><main>There is no current public installer.</main>"
    ).encode()

    assert module.extract_route_projection(
        route="/",
        headers={module.PROJECTION_HEADER: encode_header(withheld)},
        body=body,
        content_type="text/html",
    ) == withheld

    platform_body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(withheld)
        + "</script><main>No Windows downloads are available.</main>"
    ).encode()
    assert module.extract_route_projection(
        route="/downloads",
        headers={module.PROJECTION_HEADER: encode_header(withheld)},
        body=platform_body,
        content_type="text/html",
    ) == withheld


def test_review_copy_can_name_the_withheld_claim_without_becoming_optimistic() -> None:
    module = load_module()
    withheld = projection(
        channel="preview",
        rolloutState="public_release_review_required",
        supportabilityState="review_required",
        releaseDecisionStatus="review_required",
    )
    body = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(withheld)
        + "</script><main>"
        "Published release notes remain inspectable without asserting that "
        "an installer is ready. Account history remains available, but it "
        "does not establish installer availability."
        "</main>"
    ).encode()

    assert module.extract_route_projection(
        route="/now",
        headers={module.PROJECTION_HEADER: encode_header(withheld)},
        body=body,
        content_type="text/html",
    ) == withheld

def test_rendered_platform_claims_must_match_available_platforms() -> None:
    module = load_module()
    mac_preview = projection(
        channel="preview",
        rolloutState="preview",
        supportabilityState="preview_supported",
        availablePlatforms=["macos"],
        primaryHeadByPlatform={"macos": "avalonia"},
        artifactCount=1,
        releaseDecisionStatus="preview_ready",
    )
    contradictory = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(mac_preview)
        + "</script><main>Windows and Linux downloads are live.</main>"
    ).encode()

    with pytest.raises(module.ConvergenceError, match="availablePlatforms"):
        module.extract_route_projection(
            route="/downloads",
            headers={module.PROJECTION_HEADER: encode_header(mac_preview)},
            body=contradictory,
            content_type="text/html",
        )

    matching = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(mac_preview)
        + "</script><main>macOS downloads are live.</main>"
    ).encode()
    assert module.extract_route_projection(
        route="/downloads",
        headers={module.PROJECTION_HEADER: encode_header(mac_preview)},
        body=matching,
        content_type="text/html",
    ) == mac_preview

    mixed_claims = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(mac_preview)
        + "</script><main>Windows downloads are unavailable. "
        "Mac downloads are live.</main>"
    ).encode()
    assert module.extract_route_projection(
        route="/downloads",
        headers={module.PROJECTION_HEADER: encode_header(mac_preview)},
        body=mixed_claims,
        content_type="text/html",
    ) == mac_preview


def test_labeled_rendered_release_fields_must_match_projection() -> None:
    module = load_module()
    current = projection()
    contradictory = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(current)
        + "</script><main>Release version: 5.9.0. "
        "Release channel: public_stable. Artifact count: 2.</main>"
    ).encode()

    with pytest.raises(module.ConvergenceError, match="releaseVersion"):
        module.extract_route_projection(
            route="/status",
            headers={module.PROJECTION_HEADER: encode_header(current)},
            body=contradictory,
            content_type="text/html",
        )

    matching = (
        '<script id="chummer-release-truth" type="application/json">'
        + json.dumps(current)
        + "</script><main>Release version: 6.2.0. "
        "Release channel: public_stable. Artifact count: 2.</main>"
    ).encode()
    assert module.extract_route_projection(
        route="/status",
        headers={module.PROJECTION_HEADER: encode_header(current)},
        body=matching,
        content_type="text/html",
    ) == current


def test_legacy_status_alias_is_rejected() -> None:
    module = load_module()
    aliased = projection()
    aliased["status"] = aliased.pop("releaseStatus")

    with pytest.raises(module.ConvergenceError, match="unknown release-truth fields"):
        module.canonicalize_projection(aliased, source="manifest")


@pytest.mark.parametrize(
    ("content_type", "body"),
    [
        ("application/json", b'{"version":"6.1.0","status":"published"}'),
        ("text/html", b"<html><body>Current stable release.</body></html>"),
        ("image/svg+xml", b"<svg><text>Current stable release.</text></svg>"),
    ],
)
def test_textual_body_without_embedded_release_truth_is_rejected(
    content_type: str,
    body: bytes,
) -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match="missing embedded releaseTruth"):
        module.extract_route_projection(
            route="/downloads",
            headers={module.PROJECTION_HEADER: encode_header(projection())},
            body=body,
            content_type=content_type,
        )


def test_native_manifest_cannot_contradict_header_by_omitting_projection() -> None:
    module = load_module()
    stale_manifest = {
        "version": "6.1.0",
        "channel": "public_stable",
        "status": "published",
        "rolloutState": "public_stable",
    }

    with pytest.raises(module.ConvergenceError, match="missing embedded releaseTruth"):
        module.extract_route_projection(
            route="/downloads/RELEASE_CHANNEL.generated.json",
            headers={module.PROJECTION_HEADER: encode_header(projection())},
            body=json.dumps(stale_manifest).encode(),
            content_type="application/json",
        )


def test_embedded_projection_cannot_mask_stale_native_manifest_claims() -> None:
    module = load_module()
    current = projection()
    stale_manifest = {
        "version": "6.1.0",
        "channel": current["channel"],
        "status": current["releaseStatus"],
        "rolloutState": current["rolloutState"],
        "supportabilityState": current["supportabilityState"],
        "knownIssueSummary": current["knownIssueSummary"],
        "downloads": [
            {
                "id": "only-one",
                "platform": "windows",
                "head": "avalonia",
                "installAccessClass": "open_public",
            }
        ],
        "releaseTruth": current,
    }

    with pytest.raises(module.ConvergenceError, match=r"native body/releaseTruth drift"):
        module.extract_route_projection(
            route="/downloads/releases.json",
            headers={module.PROJECTION_HEADER: encode_header(current)},
            body=json.dumps(stale_manifest).encode(),
            content_type="application/json",
        )


@pytest.mark.parametrize(
    ("downloads", "expected_field"),
    [
        (
            [
                {"platform": "windows", "head": "avalonia", "installAccessClass": "open_public"},
                {"platform": "windows", "head": "avalonia", "installAccessClass": "open_public"},
            ],
            "availablePlatforms",
        ),
        (
            [
                {"platform": "linux", "head": "legacy", "installAccessClass": "open_public"},
                {"platform": "windows", "head": "legacy", "installAccessClass": "open_public"},
            ],
            "primaryHeadByPlatform",
        ),
        (
            [
                {"platform": "linux", "head": "avalonia", "installAccessClass": "account_required"},
                {"platform": "windows", "head": "avalonia", "installAccessClass": "open_public"},
            ],
            "downloadAccessPosture",
        ),
    ],
)
def test_same_count_native_shelf_cannot_mask_projection_drift(
    downloads,
    expected_field: str,
) -> None:
    module = load_module()
    current = projection()
    payload = {"downloads": downloads, "releaseTruth": current}

    with pytest.raises(module.ConvergenceError, match=expected_field):
        module.extract_route_projection(
            route="/downloads/releases.json",
            headers={module.PROJECTION_HEADER: encode_header(current)},
            body=json.dumps(payload).encode(),
            content_type="application/json",
        )


def test_compatibility_manifest_prefers_canonical_platform_id_over_display_label() -> None:
    module = load_module()
    current = projection()
    payload = {
        "downloads": [
            {
                "platform": "Avalonia Desktop Linux Installer",
                "platformId": "linux",
                "head": "avalonia",
                "installAccessClass": "open_public",
            },
            {
                "platform": "Avalonia Desktop Windows X64 Installer",
                "platformId": "windows-x64",
                "head": "avalonia",
                "installAccessClass": "open_public",
            },
        ],
        "releaseTruth": current,
    }

    assert module.extract_route_projection(
        route="/downloads/releases.json",
        headers={module.PROJECTION_HEADER: encode_header(current)},
        body=json.dumps(payload).encode(),
        content_type="application/json",
    ) == current


def test_invalid_decision_literal_is_rejected() -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match="releaseDecisionStatus"):
        module.canonicalize_projection(
            projection(releaseDecisionStatus="approved"),
            source="authority",
        )


def test_empty_shelf_requires_review_and_unavailable_posture() -> None:
    module = load_module()
    valid = projection(
        availablePlatforms=[],
        primaryHeadByPlatform={},
        artifactCount=0,
        downloadAccessPosture="unavailable",
        releaseDecisionStatus="review_required",
    )

    normalized = module.canonicalize_projection(valid, source="authority")

    assert normalized["artifactCount"] == 0
    with pytest.raises(module.ConvergenceError, match="empty shelf"):
        module.canonicalize_projection(
            {**valid, "releaseDecisionStatus": "stable_ready"},
            source="authority",
        )


def test_nonempty_shelf_cannot_claim_unavailable_posture() -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match="non-empty shelf"):
        module.canonicalize_projection(
            projection(downloadAccessPosture="unavailable"),
            source="authority",
        )


def test_projection_rejects_unknown_fields_and_short_registry_commit() -> None:
    module = load_module()

    with pytest.raises(module.ConvergenceError, match="unknown release-truth fields"):
        module.canonicalize_projection(
            projection(registryRepository="ArchonMegalon/chummer6-hub-registry"),
            source="authority",
        )
    with pytest.raises(module.ConvergenceError, match="registryCommit"):
        module.canonicalize_projection(
            projection(registryCommit="b" * 7),
            source="authority",
        )


def test_expected_candidate_binding_requires_exact_release_digests() -> None:
    module = load_module()
    current = projection()
    expected = {
        "releaseVersion": current["releaseVersion"],
        "manifestSha256": current["manifestSha256"],
        "releaseDecisionSha256": current["releaseDecisionSha256"],
    }

    module.validate_expected_release_truth(current, expected)

    with pytest.raises(module.ConvergenceError, match="candidate release truth mismatch"):
        module.validate_expected_release_truth(
            current,
            {**expected, "manifestSha256": "f" * 64},
        )
    with pytest.raises(module.ConvergenceError, match="lower-case SHA-256"):
        module.validate_expected_release_truth(
            current,
            {**expected, "releaseDecisionSha256": "F" * 64},
        )


def test_expected_candidate_cli_binding_is_all_or_nothing() -> None:
    module = load_module()
    args = module.parse_args(
        [
            "--expected-release-version",
            "6.2.0",
            "--expected-manifest-sha256",
            "a" * 64,
            "--expected-release-decision-sha256",
            "c" * 64,
        ]
    )

    assert module._expected_release_truth_from_args(args) == {
        "releaseVersion": "6.2.0",
        "manifestSha256": "a" * 64,
        "releaseDecisionSha256": "c" * 64,
    }

    incomplete = module.parse_args(
        ["--expected-release-version", "6.2.0"]
    )
    with pytest.raises(module.ConvergenceError, match="binding is incomplete"):
        module._expected_release_truth_from_args(incomplete)


def test_incomplete_expected_candidate_cli_emits_failure_receipt_without_network(
    monkeypatch,
    capsys,
) -> None:
    module = load_module()

    def unexpected_network(*args, **kwargs):
        raise AssertionError("network verification must not run")

    monkeypatch.setattr(module, "verify_live", unexpected_network)

    assert module.main(["--expected-release-version", "6.2.0"]) == 1
    receipt = json.loads(capsys.readouterr().out)
    assert receipt["status"] == "fail"
    assert receipt["generatedAtUtc"].endswith("Z")
    assert "expected release binding is incomplete" in receipt["failures"][0]


def test_complete_expected_candidate_cli_is_forwarded_to_live_authority_check(
    monkeypatch,
    capsys,
) -> None:
    module = load_module()
    captured = {}

    def fake_verify_live(*args, **kwargs):
        captured.update(kwargs)
        return {"status": "pass"}

    monkeypatch.setattr(module, "verify_live", fake_verify_live)

    assert module.main(
        [
            "--expected-release-version",
            "6.2.0",
            "--expected-manifest-sha256",
            "a" * 64,
            "--expected-release-decision-sha256",
            "c" * 64,
        ]
    ) == 0
    assert json.loads(capsys.readouterr().out) == {"status": "pass"}
    assert captured["expected_release_truth"] == {
        "releaseVersion": "6.2.0",
        "manifestSha256": "a" * 64,
        "releaseDecisionSha256": "c" * 64,
    }


def test_committed_generation_routes_are_independent_of_current() -> None:
    module = load_module()

    routes = module.generation_routes("candidate-20260718.1")

    assert routes == (
        "/api/public/release-truth/g/candidate-20260718.1",
        "/downloads/g/candidate-20260718.1/releases.json",
        "/downloads/g/candidate-20260718.1/RELEASE_CHANNEL.generated.json",
        "/downloads/g/candidate-20260718.1/releases.json/",
    )
    with pytest.raises(module.ConvergenceError, match="traversal-safe"):
        module.generation_routes("../current")


def test_default_routes_cover_help_and_release_concierges() -> None:
    module = load_module()

    assert "/help" in module.DEFAULT_ROUTES
    assert "/downloads/concierge" in module.DEFAULT_ROUTES
    assert "/now/concierge" in module.DEFAULT_ROUTES
    assert "/now/concierge/read_notes" in module.DEFAULT_ROUTES
    assert "/Now/" in module.DEFAULT_ROUTES
    assert "/Help/" in module.DEFAULT_ROUTES
    assert "/api/v1/install-linking/continuation" in module.DEFAULT_ROUTES
    assert "/api/v1/install-linking/continuation/support" in module.DEFAULT_ROUTES
    assert "/api/v1/install-linking/continuation/update" in module.DEFAULT_ROUTES
    assert "/api/v1/install-linking/continuation/rollback" in module.DEFAULT_ROUTES


def test_dynamic_install_routes_are_discovered_for_current_and_generation() -> None:
    module = load_module()
    body = json.dumps(
        {
            "downloads": [
                {"id": "private", "installAccessClass": "account_required"},
                {"id": "public-win-x64", "installAccessClass": "open_public"},
            ]
        }
    ).encode()

    assert module.discover_install_route(body) == "/downloads/install/public-win-x64"
    assert module.discover_install_route(
        body,
        generation_id="candidate-20260718.1",
    ) == "/downloads/g/candidate-20260718.1/install/public-win-x64"


def test_redirecting_installer_source_hop_is_captured_with_head_only() -> None:
    module = load_module()
    current = projection()
    headers = Message()
    headers[module.PROJECTION_HEADER] = encode_header(current)
    headers[module.AUTHORITY_SNAPSHOT_SHA256_HEADER] = AUTHORITY_SNAPSHOT_SHA256
    headers["Content-Type"] = "text/html"

    class RedirectingOpener:
        method = None

        def open(self, request, timeout):
            self.method = request.get_method()
            raise HTTPError(
                request.full_url,
                302,
                "Found",
                headers,
                io.BytesIO(b""),
            )

    opener = RedirectingOpener()
    observed_headers, body, content_type = module.fetch_route(
        opener,
        "https://chummer.run/",
        "/downloads/install/public-win-x64",
        1.0,
        method="HEAD",
        accept_redirect_response=True,
    )

    assert opener.method == "HEAD"
    assert body == b""
    assert content_type == "text/html"
    assert module.extract_route_projection(
        route="/downloads/install/public-win-x64",
        headers=observed_headers,
        body=body,
        content_type=content_type,
        require_body_projection=False,
    ) == current


def test_review_required_installer_source_hop_accepts_governed_409_head_only() -> None:
    module = load_module()
    current = projection(releaseDecisionStatus="review_required")
    headers = Message()
    headers[module.PROJECTION_HEADER] = encode_header(current)
    headers[module.AUTHORITY_SNAPSHOT_SHA256_HEADER] = AUTHORITY_SNAPSHOT_SHA256
    headers["Content-Type"] = "application/json"

    class ReviewRequiredOpener:
        method = None

        def open(self, request, timeout):
            self.method = request.get_method()
            raise HTTPError(
                request.full_url,
                409,
                "Conflict",
                headers,
                io.BytesIO(b""),
            )

    opener = ReviewRequiredOpener()
    with pytest.raises(module.ConvergenceError, match="HTTP 409"):
        module.fetch_route(
            opener,
            "https://chummer.run/",
            "/status",
            1.0,
        )

    observed_headers, body, content_type = module.fetch_route(
        opener,
        "https://chummer.run/",
        "/downloads/install/public-win-x64",
        1.0,
        method="HEAD",
        accept_redirect_response=True,
        accepted_error_statuses=module._accepted_handoff_error_statuses(current),
    )

    assert opener.method == "HEAD"
    assert body == b""
    assert content_type == "application/json"
    assert module.extract_route_projection(
        route="/downloads/install/public-win-x64",
        headers=observed_headers,
        body=body,
        content_type=content_type,
        require_body_projection=False,
    ) == current


def test_stable_installer_source_hop_rejects_governed_409() -> None:
    module = load_module()
    current = projection()
    headers = Message()
    headers[module.PROJECTION_HEADER] = encode_header(current)
    headers[module.AUTHORITY_SNAPSHOT_SHA256_HEADER] = AUTHORITY_SNAPSHOT_SHA256
    headers["Content-Type"] = "application/json"

    class ConflictingStableOpener:
        def open(self, request, timeout):
            raise HTTPError(
                request.full_url,
                409,
                "Conflict",
                headers,
                io.BytesIO(b""),
            )

    with pytest.raises(module.ConvergenceError, match="HTTP 409"):
        module.fetch_route(
            ConflictingStableOpener(),
            "https://chummer.run/",
            "/downloads/install/public-win-x64",
            1.0,
            method="HEAD",
            accept_redirect_response=True,
            accepted_error_statuses=module._accepted_handoff_error_statuses(current),
        )


def test_failure_receipt_has_the_exact_seventeen_field_contract() -> None:
    module = load_module()

    receipt = module.build_failure_receipt(
        "/help: missing embedded releaseTruth",
        generated_at_utc="2026-07-20T21:00:00Z",
    )

    assert set(receipt) == {
        "contractName",
        "contractVersion",
        "generatedAtUtc",
        "status",
        "mismatchCount",
        "failureCount",
        "mismatches",
        "failures",
        "authorityRoute",
        "checkedRouteCount",
        "checkedRoutes",
        "comparedFields",
        "releaseTruth",
        "manifestSha256",
        "releaseDecisionStatus",
        "releaseDecisionSha256",
        "authoritySnapshotSha256",
    }
    assert receipt["generatedAtUtc"] == "2026-07-20T21:00:00Z"
    assert "error" not in receipt


def test_generation_failure_receipt_names_generation_authority_route(
    monkeypatch,
    capsys,
) -> None:
    module = load_module()

    def fail_verification(*args, **kwargs):
        raise module.ConvergenceError("generation route drift")

    monkeypatch.setattr(module, "verify_live", fail_verification)

    assert module.main(["--generation-id", "candidate-20260718.1"]) == 1
    receipt = json.loads(capsys.readouterr().out)
    assert receipt["authorityRoute"] == (
        "/api/v1/public/release-truth/g/candidate-20260718.1"
    )
