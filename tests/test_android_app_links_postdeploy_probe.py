from __future__ import annotations

from dataclasses import asdict
from email.message import Message
import importlib.util
import io
import json
from pathlib import Path
import sys
from urllib.error import HTTPError, URLError
from urllib.request import Request

import pytest


REPO_ROOT = Path(__file__).resolve().parents[1]
SCRIPT_PATH = REPO_ROOT / "scripts" / "probe_android_app_links_postdeploy.py"
ASSET_LINKS_PATH = (
    REPO_ROOT / "tests/fixtures/android-app-links/documented-play-association.json"
)


def load_module():
    spec = importlib.util.spec_from_file_location(
        "probe_android_app_links_postdeploy",
        SCRIPT_PATH,
    )
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class FakeResponse:
    def __init__(
        self,
        body: bytes,
        *,
        status: int = 200,
        content_type: str = "application/json",
        final_url: str,
    ) -> None:
        self._body = io.BytesIO(body)
        self._status = status
        self._final_url = final_url
        self.headers = Message()
        self.headers["Content-Type"] = content_type

    def __enter__(self):
        return self

    def __exit__(self, exception_type, exception, traceback) -> None:
        return None

    def getcode(self) -> int:
        return self._status

    def geturl(self) -> str:
        return self._final_url

    def read(self, size: int = -1) -> bytes:
        return self._body.read(size)


def success_response(module, body: bytes | None = None) -> FakeResponse:
    return FakeResponse(
        ASSET_LINKS_PATH.read_bytes() if body is None else body,
        final_url=module.ASSET_LINKS_URL,
    )


def test_probe_uses_only_the_exact_https_url_and_reports_bounded_authority() -> None:
    module = load_module()
    requests: list[tuple[Request, int]] = []

    def open_url(request: Request, timeout: int) -> FakeResponse:
        requests.append((request, timeout))
        return success_response(module)

    result = module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH, open_url=open_url)

    assert len(requests) == 1
    request, timeout = requests[0]
    assert request.full_url == "https://chummer.run/.well-known/assetlinks.json"
    assert request.get_method() == "GET"
    assert timeout == 20
    assert request.get_header("Accept") == "application/json"
    assert request.get_header("Accept-encoding") == "identity"
    assert asdict(result) == {
        "contract_name": "chummer.android.digital_asset_links_postdeploy/v2",
        "status": "pass",
        "url": "https://chummer.run/.well-known/assetlinks.json",
        "final_url": "https://chummer.run/.well-known/assetlinks.json",
        "http_status": 200,
        "content_type": "application/json",
        "payload_sha256": module.hashlib.sha256(ASSET_LINKS_PATH.read_bytes()).hexdigest(),
        "association_file_matches": True,
        "device_verification_evaluated": False,
        "deployment_authority_evaluated": False,
    }


def test_redirect_handler_and_changed_final_url_fail_closed() -> None:
    module = load_module()
    handler = module.NoRedirectHandler()
    assert handler.redirect_request(None, None, 302, "Found", {}, "https://evil.test") is None

    def redirected(_request: Request, _timeout: int) -> FakeResponse:
        return FakeResponse(
            ASSET_LINKS_PATH.read_bytes(),
            final_url="https://www.chummer.run/.well-known/assetlinks.json",
        )

    with pytest.raises(module.AppLinksProbeFailure, match="redirect_forbidden"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH, open_url=redirected)


def test_http_redirect_is_rejected_without_following() -> None:
    module = load_module()

    def redirect(request: Request, _timeout: int):
        raise HTTPError(
            request.full_url,
            302,
            "Found",
            {"Location": "https://evil.test/assetlinks.json"},
            io.BytesIO(b""),
        )

    with pytest.raises(module.AppLinksProbeFailure, match="redirect_forbidden"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH, open_url=redirect)

    with pytest.raises(module.AppLinksProbeFailure, match="redirect_forbidden"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: FakeResponse(
                b"",
                status=302,
                final_url=module.ASSET_LINKS_URL,
            )
        )


def test_cloudflare_1033_is_explicitly_unreachable() -> None:
    module = load_module()

    def unavailable(request: Request, _timeout: int):
        raise HTTPError(
            request.full_url,
            530,
            "Origin DNS Error",
            {"Content-Type": "text/plain", "Server": "cloudflare"},
            io.BytesIO(b"error code: 1033\n"),
        )

    with pytest.raises(
        module.AppLinksProbeFailure,
        match="cloudflare_1033_origin_unreachable",
    ):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH, open_url=unavailable)


def test_network_failure_is_explicitly_unreachable() -> None:
    module = load_module()

    def unreachable(_request: Request, _timeout: int):
        raise URLError("network down")

    with pytest.raises(module.AppLinksProbeFailure, match="public_origin_unreachable"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH, open_url=unreachable)


def test_non_200_and_non_json_responses_fail_closed() -> None:
    module = load_module()

    with pytest.raises(module.AppLinksProbeFailure, match="unexpected_http_status_503"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: FakeResponse(
                ASSET_LINKS_PATH.read_bytes(),
                status=503,
                final_url=module.ASSET_LINKS_URL,
            )
        )

    with pytest.raises(
        module.AppLinksProbeFailure,
        match="content_type_not_application_json",
    ):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: FakeResponse(
                ASSET_LINKS_PATH.read_bytes(),
                content_type="text/plain; charset=utf-8",
                final_url=module.ASSET_LINKS_URL,
            )
        )


def test_semantic_and_byte_drift_fail_independently() -> None:
    module = load_module()
    tracked = json.loads(ASSET_LINKS_PATH.read_bytes())
    tracked[0]["target"]["package_name"] = "com.example.wrong"
    semantic_drift = (json.dumps(tracked, indent=2) + "\n").encode("utf-8")

    with pytest.raises(module.AppLinksProbeFailure, match="assetlinks_semantic_mismatch"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: success_response(module, semantic_drift)
        )

    same_semantics_different_bytes = json.dumps(
        json.loads(ASSET_LINKS_PATH.read_bytes()),
        separators=(",", ":"),
    ).encode("utf-8")
    with pytest.raises(module.AppLinksProbeFailure, match="assetlinks_byte_mismatch"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: success_response(
                module,
                same_semantics_different_bytes,
            )
        )


def test_duplicate_keys_and_oversized_payloads_fail_closed() -> None:
    module = load_module()
    duplicate_key = b'[{"relation":[],"relation":[],"target":{}}]'
    with pytest.raises(module.AppLinksProbeFailure, match="live_assetlinks_invalid_json"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: success_response(module, duplicate_key)
        )

    oversized = b" " * (module.MAXIMUM_RESPONSE_BYTES + 1)
    with pytest.raises(module.AppLinksProbeFailure, match="live_assetlinks_too_large"):
        module.probe_android_app_links(tracked_path=ASSET_LINKS_PATH,
            open_url=lambda _request, _timeout: success_response(module, oversized)
        )


def test_cli_rejects_url_overrides_without_network_access(capsys) -> None:
    module = load_module()
    called = False

    def forbidden_probe():
        nonlocal called
        called = True

    module.probe_android_app_links = forbidden_probe
    assert module.main(["--url", "https://evil.test/assetlinks.json"]) == 2
    assert called is False
    assert "usage: probe_android_app_links_postdeploy.py" in capsys.readouterr().err


def test_default_cli_and_library_require_explicit_input_before_network(monkeypatch) -> None:
    module = load_module()

    def forbidden(*args, **kwargs):
        pytest.fail("default-off probe must not access the network")

    with pytest.raises(module.AppLinksProbeFailure, match="expected_association_required"):
        module.probe_android_app_links(open_url=forbidden)
    monkeypatch.setattr(module, "probe_android_app_links", forbidden)
    assert module.main([]) == 2


@pytest.mark.parametrize("change", [
    "empty", "package", "namespace", "relation", "extra_field", "extra_statement",
    "unknown_signer", "extra_signer", "duplicate_signer", "duplicate_key", "non_finite",
])
def test_expected_document_cannot_grant_new_authority(tmp_path, change) -> None:
    module = load_module()
    payload = json.loads(ASSET_LINKS_PATH.read_bytes())
    target = payload[0]["target"]
    if change == "empty":
        payload = []
    elif change == "package":
        target["package_name"] = "com.example.attacker"
    elif change == "namespace":
        target["namespace"] = "web"
    elif change == "relation":
        payload[0]["relation"] = ["delegate_permission/common.get_login_creds"]
    elif change == "extra_field":
        target["additional_authority"] = True
    elif change == "extra_statement":
        payload.append(payload[0])
    elif change == "unknown_signer":
        target["sha256_cert_fingerprints"] = [":".join(["AA"] * 32)]
    elif change == "extra_signer":
        target["sha256_cert_fingerprints"].append(":".join(["AA"] * 32))
    elif change == "duplicate_signer":
        target["sha256_cert_fingerprints"] *= 2
    raw = json.dumps(payload).encode()
    if change == "duplicate_key":
        raw = b'[{"target":{},"target":{}}]'
    elif change == "non_finite":
        raw = b'[NaN]'
    expected = tmp_path / "expected.json"
    expected.write_bytes(raw)

    def forbidden(*args):
        pytest.fail("invalid expected authority must fail before network")

    with pytest.raises(module.AppLinksProbeFailure):
        module.probe_android_app_links(open_url=forbidden, tracked_path=expected)


@pytest.mark.parametrize("kind", ["missing", "directory", "symlink", "oversized"])
def test_expected_file_is_bounded_and_regular(tmp_path, kind) -> None:
    module = load_module()
    path = tmp_path / "expected.json"
    if kind == "directory":
        path.mkdir()
    elif kind == "symlink":
        path.symlink_to(ASSET_LINKS_PATH)
    elif kind == "oversized":
        path.write_bytes(b" " * (module.MAXIMUM_RESPONSE_BYTES + 1))

    def forbidden(*args):
        pytest.fail("invalid input must fail before network")

    with pytest.raises(module.AppLinksProbeFailure):
        module.probe_android_app_links(open_url=forbidden, tracked_path=path)


@pytest.mark.parametrize("status", [201, 204, 301, 307, 308, 401, 404, 500])
def test_only_exact_http_200_is_accepted(status) -> None:
    module = load_module()
    with pytest.raises(module.AppLinksProbeFailure):
        module.probe_android_app_links(
            tracked_path=ASSET_LINKS_PATH,
            open_url=lambda *_: FakeResponse(
                ASSET_LINKS_PATH.read_bytes(), status=status, final_url=module.ASSET_LINKS_URL,
            ),
        )


@pytest.mark.parametrize("header", ["duplicate_type", "encoding", "duplicate_encoding"])
def test_ambiguous_mime_and_encoded_bodies_fail(header) -> None:
    module = load_module()
    response = success_response(module)
    if header == "duplicate_type":
        response.headers["Content-Type"] = "text/plain"
    elif header == "encoding":
        response.headers["Content-Encoding"] = "gzip"
    else:
        response.headers["Content-Encoding"] = "identity"
        response.headers["Content-Encoding"] = "identity"
    with pytest.raises(module.AppLinksProbeFailure):
        module.probe_android_app_links(
            tracked_path=ASSET_LINKS_PATH, open_url=lambda *_: response,
        )


def test_live_extra_signer_is_not_adopted_as_authority() -> None:
    module = load_module()
    payload = json.loads(ASSET_LINKS_PATH.read_bytes())
    payload[0]["target"]["sha256_cert_fingerprints"].append(":".join(["AA"] * 32))
    with pytest.raises(module.AppLinksProbeFailure, match="assetlinks_semantic_mismatch"):
        module.probe_android_app_links(
            tracked_path=ASSET_LINKS_PATH,
            open_url=lambda *_: success_response(module, json.dumps(payload).encode()),
        )


def test_real_transport_disables_proxies_and_redirects(monkeypatch) -> None:
    module = load_module()
    calls = []

    class Opener:
        def open(self, request, timeout):
            calls.append((request, timeout))
            return "response"

    def build(*handlers):
        assert len(handlers) == 2
        assert isinstance(handlers[0], module.ProxyHandler)
        assert handlers[0].proxies == {}
        assert isinstance(handlers[1], module.NoRedirectHandler)
        return Opener()

    monkeypatch.setattr(module, "build_opener", build)
    request = Request(module.ASSET_LINKS_URL)
    assert module._open_without_redirects(request, 20) == "response"
    assert calls == [(request, 20)]


def test_explicit_cli_input_and_bounded_result(monkeypatch, capsys) -> None:
    module = load_module()
    probe = module.probe_android_app_links

    def offline(*, tracked_path):
        assert tracked_path == ASSET_LINKS_PATH
        return probe(tracked_path=tracked_path, open_url=lambda *_: success_response(module))

    monkeypatch.setattr(module, "probe_android_app_links", offline)
    assert module.main(["--expected-association", str(ASSET_LINKS_PATH)]) == 0
    result = json.loads(capsys.readouterr().out)
    assert result["association_file_matches"] is True
    assert result["device_verification_evaluated"] is False
    assert result["deployment_authority_evaluated"] is False
