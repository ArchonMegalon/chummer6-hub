# Android App Links

The installed Android app registers `https://chummer.run/app/install-link` for `com.myexternalbrain.chummer`. Android uses the site's Digital Asset Links association to verify which signed applications can handle that link. The Play-installed APK signer recorded in the [physical-device observation](https://github.com/ArchonMegalon/chummer-android/blob/cb84cd6367560a1d2446fc9585e05b36b51a1f0c/play/evidence/preview191-physical-observation.md) is:

```text
03:5D:F3:7B:31:C5:99:D3:22:1A:AB:FD:A7:D9:E3:CD:FE:65:75:2B:D6:E6:0E:70:C6:40:78:0C:51:DD:90:8F
```

On 9 December 2026 the public response and the association file mounted read-only in the Hub had identical SHA-256 `0c2f84b16e63e341f51a9d0960917bc2f4459f096f1008b80e1a5e7f92573a1c`. Both listed three signing certificates. The repository fixture covers the documented Play signer only. Keep the mounted association in place until the other two certificates have been identified and their installed-client requirements reviewed.

## Verify the documented single-signer candidate

Run the offline contract tests with:

```sh
python3 -m pytest -q tests/test_android_app_links_postdeploy_probe.py
```

To compare an independently reviewed single-signer candidate with the public endpoint, pass its exact file:

```sh
python3 scripts/probe_android_app_links_postdeploy.py --expected-association /path/to/reviewed-association.json
```

The probe makes an anonymous GET to the canonical HTTPS origin, refuses redirects, checks the response type and exact signing statement, and compares the bytes. A three-signer response fails this single-signer comparison. The probe never changes the association. Treat a mismatch as a reason to inspect the serving configuration and signing records. Device-level verification also requires exercising the link on an installed Android app.

For signer rotation, review authenticated Play signing records or independently verified installed APKs first. Account for each existing association before changing the approved signer set, the probe and the served document.
