from __future__ import annotations

import base64
import hashlib
import importlib.util
import json
from pathlib import Path
import sys

import pytest


@pytest.fixture
def materializer():
    path = Path(__file__).resolve().parents[1] / "scripts" / "materialize_release_ready_receipt.py"
    name = "release_ready_registry_authority_test"
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def authority_envelope(module):
    manifest = {
        "status": "published",
        "version": "run-runtime-authority-test",
        "channelId": "preview",
        "supportabilityState": "review_required",
        "rolloutState": "coverage_incomplete",
        "publishedAt": module.now_iso(),
    }
    manifest_bytes = json.dumps(manifest, sort_keys=True, separators=(",", ":")).encode()
    decision_bytes = b'{"status":"review_required"}'
    snapshot = {
        "authorityContract": "chummer.release-authority-snapshot/v2",
        "releaseVersion": manifest["version"],
        "channel": manifest["channelId"],
        "status": manifest["status"],
        "manifestSha256": hashlib.sha256(manifest_bytes).hexdigest(),
        "releaseDecisionSha256": hashlib.sha256(decision_bytes).hexdigest(),
        "releaseDecisionStatus": "review_required",
    }
    snapshot_bytes = json.dumps(snapshot, sort_keys=True, separators=(",", ":")).encode()
    return {
        "current": {
            "releaseVersion": manifest["version"],
            "snapshotSha256": hashlib.sha256(snapshot_bytes).hexdigest(),
            "decisionSha256": hashlib.sha256(decision_bytes).hexdigest(),
            "status": snapshot["releaseDecisionStatus"],
        },
        "snapshot": snapshot,
        "snapshotBytes": base64.b64encode(snapshot_bytes).decode(),
        "manifestBytes": base64.b64encode(manifest_bytes).decode(),
        "releaseDecisionBytes": base64.b64encode(decision_bytes).decode(),
    }, manifest_bytes, manifest


def install_pointer(module, tmp_path, monkeypatch):
    published = tmp_path / "registry" / "published"
    published.mkdir(parents=True)
    (published / "RELEASE_CHANNEL.generated.json").write_text(json.dumps({
        "contractName": module.REGISTRY_RELEASE_PROJECTION_POINTER_CONTRACT_NAME,
        "status": "not_runtime_authority",
    }))
    monkeypatch.setattr(module, "REGISTRY_PUBLISHED_ROOT", published)
    monkeypatch.setattr(module, "RUN_SERVICES_ROOT", tmp_path / "services with spaces")


def test_pointer_requires_runtime_authority_and_binds_exact_manifest(materializer, tmp_path, monkeypatch):
    module = materializer
    install_pointer(module, tmp_path, monkeypatch)
    envelope, raw, manifest = authority_envelope(module)
    fetched = []

    def fetch(url):
        fetched.append(url)
        return envelope

    monkeypatch.setattr(module, "fetch_registry_release_authority", fetch)
    with pytest.raises(ValueError, match="runtime Registry release authority URL is not configured"):
        module.prepare_current_release_channel({}, force_refresh=True)
    assert fetched == []

    url = "https://registry.example/api/v1/registry/release-authority/current"
    path, actual, payload = module.prepare_current_release_channel({
        module.REGISTRY_RELEASE_AUTHORITY_CURRENT_URL_ENV: url,
    }, force_refresh=True)
    assert fetched == [url]
    assert actual == raw == path.read_bytes()
    assert payload == manifest
    assert path.stat().st_mode & 0o777 == 0o600
    assert module.current_release_channel_path() == path
    assert module.prepare_current_release_channel({}) == (path, raw, manifest)
    assert fetched == [url]

    # Bind the actual manifest bytes, never the repository's non-authority
    # pointer. Temporary program inputs keep this unit test off live receipts.
    launcher = tmp_path / "test-launcher.py"
    launcher.write_text("# unit-test fixture only\n")
    monkeypatch.setattr(module, "VERIFY_SCRIPT", launcher)
    monkeypatch.setattr(module, "RELEASE_VERIFIER_BOUND_PROGRAMS", (("fixture", launcher),))
    monkeypatch.setattr(module, "current_release_execution_environment", lambda: {})
    binding = module.current_release_verifier_replay_binding()
    assert binding["release_channel_sha256"] == hashlib.sha256(raw).hexdigest()
    assert binding["release_version"] == manifest["version"]


@pytest.mark.parametrize("field", ["manifestBytes", "snapshotBytes", "releaseDecisionBytes"])
def test_runtime_authority_rejects_tampered_bytes(materializer, field):
    envelope, _, _ = authority_envelope(materializer)
    envelope[field] = base64.b64encode(b"{}").decode()
    with pytest.raises(ValueError, match="does not match|do not match"):
        materializer.validated_registry_release_manifest(envelope)


def test_duplicate_json_and_prepared_manifest_drift_fail_closed(materializer, tmp_path, monkeypatch):
    with pytest.raises(ValueError, match="duplicate key"):
        materializer.strict_json_object(b'{"status":"published","status":"blocked"}', label="fixture")
    install_pointer(materializer, tmp_path, monkeypatch)
    envelope, _, _ = authority_envelope(materializer)
    monkeypatch.setattr(materializer, "fetch_registry_release_authority", lambda _: envelope)
    path, _, _ = materializer.prepare_current_release_channel({
        materializer.REGISTRY_BASE_URL_ENV: "https://registry.example",
    })
    path.write_text("{}")
    with pytest.raises(ValueError, match="digest drifted"):
        materializer.prepare_current_release_channel({})


@pytest.mark.parametrize("url", [
    "http://registry.example/api/v1/registry/release-authority/current",
    "https://user:password@registry.example/api/v1/registry/release-authority/current",
    "https://registry.example/api/v1/registry/release-authority/current?token=fixture",
    "https://registry.example/wrong-path",
])
def test_authority_url_rejects_untrusted_endpoint_shapes(materializer, url):
    with pytest.raises(ValueError):
        materializer.release_authority_current_url({
            materializer.REGISTRY_RELEASE_AUTHORITY_CURRENT_URL_ENV: url,
        })


def test_existing_manifest_stays_offline_and_gate_policy_is_preserved(materializer, tmp_path, monkeypatch):
    module = materializer
    published = tmp_path / "legacy published"
    published.mkdir()
    _, raw, manifest = authority_envelope(module)
    path = published / "RELEASE_CHANNEL.generated.json"
    path.write_bytes(raw)
    monkeypatch.setattr(module, "REGISTRY_PUBLISHED_ROOT", published)

    def unexpected_fetch(_):
        raise AssertionError("An existing authoritative manifest must not trigger a network read")

    monkeypatch.setattr(module, "fetch_registry_release_authority", unexpected_fetch)
    assert module.prepare_current_release_channel({}) == (path, raw, manifest)
    environment = {
        "CHUMMER_PUBLIC_BASE_URL": "https://chummer.run",
        "CHUMMER_RELEASE_READY_GATE_TIMEOUT_SECONDS": "900",
        "CHUMMER_RELEASE_READY_GUIDE_GATE_TIMEOUT_SECONDS": "1800",
        "CHUMMER_PUBLIC_EDGE_TIMEOUT_SECONDS": "60",
        "CHUMMER_PUBLIC_EDGE_PLAYWRIGHT_REUSE_MAX_AGE_HOURS": "24",
        "CHUMMER_RELEASE_READY_SKIP_GOOGLE_OAUTH_RUNTIME_REFRESH": "0",
        "CHUMMER_RELEASE_READY_SKIP_WINDOWS_RUNTIME_REFRESH": "0",
        "CHUMMER_BLAZOR_REQUIRE_LOCAL_E2E": "0",
        "CHUMMER_BLAZOR_REQUIRE_SELF_HOST_E2E": "0",
        module.EXPECTED_RELEASE_CHANNEL_RECEIPT_SHA256_ENV: hashlib.sha256(raw).hexdigest(),
    }
    specs = module.canonical_release_gate_specs(environment)
    assert tuple(spec["name"] for spec in specs) == module.REQUIRED_RELEASE_VERIFIER_GATES
    assert "verify_mymedia_public_surface" not in module.REQUIRED_RELEASE_VERIFIER_GATES
    windows = next(spec for spec in specs if spec["name"] == "verify_windows_installer_visual_audit_intake_request")
    assert "--release-channel " + module.shlex.quote(str(path)) in windows["command"]
    ea = next(spec for spec in specs if spec["name"] == "verify_ea_operator_readiness")
    assert "verify_ea_release_component_matrix.py" in ea["command"]
    assert "ea_component_ids" in ea and "release_blocking" in ea

@pytest.mark.parametrize("status", [301, 302, 303, 307, 308])
def test_registry_authority_rejects_redirects(materializer, status):
    handler = materializer.RegistryAuthorityRedirectHandler()
    with pytest.raises(ValueError, match="returned a redirect"):
        handler.redirect_request(None, None, status, "", {}, "https://example.invalid/")
