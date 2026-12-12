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


def authority_envelope(module, **manifest_fields):
    manifest = {
        "status": "published",
        "version": "run-runtime-authority-test",
        "channelId": "preview",
        "supportabilityState": "review_required",
        "rolloutState": "coverage_incomplete",
        "publishedAt": module.now_iso(),
        **manifest_fields,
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


@pytest.fixture
def default_release_entry(materializer, tmp_path, monkeypatch):
    # Reuse the complete v2 receipt fixture; retain the production validators,
    # precheck, diagnostics, environment sanitizer, main and controller.
    from test_materialize_release_ready_receipt import passing_public_edge_postdeploy_payload

    module = materializer
    install_pointer(module, tmp_path, monkeypatch)
    envelope, raw, manifest = authority_envelope(
        module,
        version="run-test",
        channelId="public_stable",
        supportabilityState="gold_supported",
        rolloutState="public_stable",
    )
    published = tmp_path / "hub-published"
    published.mkdir()
    portal = tmp_path / "portal-manifest.json"
    portal.write_bytes(raw)
    output = published / "RELEASE_READY.generated.json"
    for name, value in {
        "ROOT": tmp_path,
        "PUBLISHED_ROOT": published,
        "OUTPUT_PATH": output,
        "DEFAULT_OUTPUT_PATH": output,
        "PUBLIC_RELEASE_SNAPSHOT": tmp_path / "snapshot.json",
        "PUBLIC_RELEASE_SNAPSHOT_READONLY_AUDIT": tmp_path / "snapshot-audit.json",
        "RELEASE_BLOCKERS_JSON": tmp_path / "blockers.json",
        "WORKSPACE_PORTAL_RELEASE_CHANNEL_CANDIDATES": (portal,),
        "CURRENT_AUXILIARY_RELEASE_RECEIPTS": (),
    }.items():
        monkeypatch.setattr(module, name, value)
    monkeypatch.setattr(module.os, "environ", {
        "PATH": module.TRUSTED_PATH,
        module.REGISTRY_BASE_URL_ENV: "https://registry.example",
    })
    monkeypatch.setattr(module, "authoritative_release_launcher_identity", lambda: {"fixture": "launcher"})
    monkeypatch.setattr(module, "current_git_head", lambda: "a" * 40)
    monkeypatch.setattr(module, "verify_google_oauth_linking_proof_receipt", lambda *a, **k: (
        True, {"status": "pass", "operator_evidence_pass": True},
    ))

    fetched = []

    def fetch(url):
        fetched.append(url)
        return envelope

    monkeypatch.setattr(module, "fetch_registry_release_authority", fetch)

    def unexpected_external_call(*args, **kwargs):
        raise AssertionError("This fixture must not run processes or make network requests")

    monkeypatch.setattr(module.subprocess, "run", unexpected_external_call)
    monkeypatch.setattr(module.subprocess, "Popen", unexpected_external_call)
    monkeypatch.setattr(module, "build_opener", unexpected_external_call)

    reached_controller = []

    def unavailable_host():
        reached_controller.append(module.current_release_channel_path())
        raise ValueError("synthetic host containment unavailable")

    monkeypatch.setattr(module, "ensure_authoritative_process_containment", unavailable_host)
    receipts = {
        "FLAGSHIP_PRODUCT_READINESS_GATE.generated.json": {
            "contract_name": "chummer.flagship_product_readiness_gate.v1",
            "status": "pass",
            "verdict": "FLAGSHIP_PRODUCT_READY",
            "summary": {
                "contract_name": "fleet.flagship_product_readiness",
                "completion_audit_status": "pass",
                "flagship_readiness_audit_status": "pass",
                "missing_count": 0,
                "scoped_missing_count": 0,
                "coverage_gap_keys": [],
                "scoped_coverage_gap_keys": [],
                "launch_critical_nested_blockers": [],
            },
        },
        "PUBLIC_EDGE_POSTDEPLOY_GATE.generated.json": passing_public_edge_postdeploy_payload(module, portal),
        "WINDOWS_INSTALLER_VISUAL_AUDIT.generated.json": {"status": "pass"},
        "GOOGLE_OAUTH_LINKING_PROOF.generated.json": {"status": "pass"},
    }
    for name, payload in receipts.items():
        (published / name).write_text(json.dumps(payload))
    return {
        "module": module,
        "raw": raw,
        "manifest": manifest,
        "portal": portal,
        "pointer": module.REGISTRY_PUBLISHED_ROOT / "RELEASE_CHANNEL.generated.json",
        "fetched": fetched,
        "reached_controller": reached_controller,
    }


@pytest.mark.parametrize("direct", [False, True], ids=["runtime-pointer", "legacy-direct"])
def test_default_entry_uses_prepared_manifest_through_real_controller(default_release_entry, direct):
    fixture = default_release_entry
    module = fixture["module"]
    if direct:
        fixture["pointer"].write_bytes(fixture["raw"])
    original_repository_bytes = fixture["pointer"].read_bytes()

    assert module.main([]) == 0

    payload = json.loads(module.OUTPUT_PATH.read_text())
    selected = module.current_release_channel_path()
    assert fixture["reached_controller"] == [selected]
    assert len(fixture["fetched"]) == (0 if direct else 1)
    assert (selected == fixture["pointer"]) is direct
    assert selected.read_bytes() == fixture["raw"]
    assert fixture["pointer"].read_bytes() == original_repository_bytes
    assert payload["global_verifier_skipped_due_current_blockers"] is False
    assert payload["current_receipt_states"]["release_channel"]["path"] == str(selected)
    assert payload["current_receipt_states"]["release_channel"]["status"] == "published"
    assert not any("FAIL release_channel:" in failure for failure in payload["failures"])
    # Genuine external host failure remains a failure; this fixture grants no release authority.
    assert payload["status"] == "fail"
    assert "synthetic host containment unavailable" in "\n".join(payload["stderr_tail"])


def test_default_entry_preview_declaration_uses_prepared_version(default_release_entry):
    fixture = default_release_entry
    module = fixture["module"]
    module.os.environ.update({
        module.CAMPAIGN_PREVIEW_RELEASE_VERSION_ENV: fixture["manifest"]["version"],
        module.CAMPAIGN_PREVIEW_SCOPE_SHA256_ENV: "a" * 64,
        module.CAMPAIGN_PREVIEW_OWNER_ENV: "release-operations",
        module.CAMPAIGN_PREVIEW_ACTIONS_ENV: '["Close the bounded release gap."]',
    })
    assert module.main([]) == 0
    payload = json.loads(module.OUTPUT_PATH.read_text())
    assert fixture["reached_controller"]
    assert payload["campaign_operability_preview"]["release_version"] == "run-test"


@pytest.mark.parametrize("phase", ["precheck", "completion"])
def test_default_entry_preserves_independent_portal_equality(default_release_entry, monkeypatch, phase):
    fixture = default_release_entry
    module = fixture["module"]

    def drift():
        fixture["portal"].write_text(json.dumps({**fixture["manifest"], "version": "run-stale"}))

    if phase == "precheck":
        drift()
    else:
        host = module.ensure_authoritative_process_containment

        def drift_at_controller():
            drift()
            return host()

        monkeypatch.setattr(module, "ensure_authoritative_process_containment", drift_at_controller)
    assert module.main([]) == 0
    payload = json.loads(module.OUTPUT_PATH.read_text())
    assert payload["status"] == "fail"
    assert bool(fixture["reached_controller"]) is (phase == "completion")
    assert any("workspace portal release channel artifact" in failure for failure in payload["failures"])


@pytest.mark.parametrize("phase", ["precheck", "completion"])
def test_default_entry_rejects_changed_prepared_bytes(default_release_entry, monkeypatch, phase):
    fixture = default_release_entry
    module = fixture["module"]

    def tamper():
        # Preserve JSON meaning and portal equality: only byte identity changes.
        module.current_release_channel_path().write_bytes(fixture["raw"] + b"\n")

    if phase == "precheck":
        external_verifier = module.verify_google_oauth_linking_proof_receipt

        def tamper_during_artifact_read(*args, **kwargs):
            tamper()
            return external_verifier(*args, **kwargs)

        monkeypatch.setattr(module, "verify_google_oauth_linking_proof_receipt", tamper_during_artifact_read)
    else:
        host = module.ensure_authoritative_process_containment

        def tamper_at_controller():
            tamper()
            return host()

        monkeypatch.setattr(module, "ensure_authoritative_process_containment", tamper_at_controller)
    assert module.main([]) == 0
    payload = json.loads(module.OUTPUT_PATH.read_text())
    assert payload["status"] == "fail"
    assert bool(fixture["reached_controller"]) is (phase == "completion")
    assert any("digest drifted" in failure for failure in payload["failures"])
    state = payload["current_receipt_states"]["release_channel"]
    assert state["load_status"] == "invalid"
    assert "digest drifted" in state["semantic_failures"][0]
    assert len(fixture["fetched"]) == 1


def test_controller_environment_revalidation_cannot_repair_tampering(default_release_entry):
    fixture = default_release_entry
    module = fixture["module"]
    environment = module.authoritative_controller_environment()
    selected = module.current_release_channel_path()
    selected.write_bytes(fixture["raw"] + b"\n")

    result = module.run_authoritative_release_controller(environment)

    assert result["returncode"] != 0
    assert "digest drifted" in result["stderr"]
    assert fixture["reached_controller"] == []
    assert selected.read_bytes() == fixture["raw"] + b"\n"
    assert len(fixture["fetched"]) == 1


def test_controller_environment_retains_expected_digest_check(default_release_entry):
    fixture = default_release_entry
    module = fixture["module"]
    environment = module.authoritative_controller_environment()
    assert environment[module.EXPECTED_RELEASE_CHANNEL_RECEIPT_SHA256_ENV] == hashlib.sha256(fixture["raw"]).hexdigest()
    environment[module.EXPECTED_RELEASE_CHANNEL_RECEIPT_SHA256_ENV] = "0" * 64
    with pytest.raises(ValueError, match="expected release channel digest is stale"):
        module.authoritative_controller_environment(environment)
    assert len(fixture["fetched"]) == 1


def test_default_entry_preserves_genuine_other_gate_blockers(default_release_entry):
    fixture = default_release_entry
    module = fixture["module"]
    (module.PUBLISHED_ROOT / "WINDOWS_INSTALLER_VISUAL_AUDIT.generated.json").write_text(json.dumps({
        "status": "fail", "failures": ["synthetic missing Windows operator evidence"],
    }))
    assert module.main([]) == 0
    payload = json.loads(module.OUTPUT_PATH.read_text())
    assert fixture["reached_controller"] == []
    assert payload["global_verifier_skipped_due_current_blockers"] is True
    assert any("synthetic missing Windows operator evidence" in failure for failure in payload["failures"])
    assert not any("FAIL release_channel:" in failure for failure in payload["failures"])
    assert payload["current_receipt_states"]["release_channel"]["path"] == str(module.current_release_channel_path())
    assert not any("RELEASE_CHANNEL=public_stable" in action for action in payload["nextActions"])


def test_projection_retry_keeps_offline_authority_disabled(default_release_entry, capsys):
    fixture = default_release_entry
    module = fixture["module"]
    module.OUTPUT_PATH.write_text(json.dumps({"contract_name": "chummer.release_ready"}))
    original = module.OUTPUT_PATH.read_bytes()
    assert module.main(["--retry-release-truth-projection"]) == 1
    assert "projection retry is offline replay and remains disabled" in capsys.readouterr().err
    assert fixture["reached_controller"] == []
    assert module.OUTPUT_PATH.read_bytes() == original
