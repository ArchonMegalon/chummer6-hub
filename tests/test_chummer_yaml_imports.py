"""Keep the Hub's small YAML subset independent of site packages and child processes."""

import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


class ChummerYamlImportsTest(unittest.TestCase):
    def test_root_and_standalone_imports_do_not_shadow_yaml(self):
        with tempfile.TemporaryDirectory() as external:
            Path(external, "yaml.py").write_text("origin = 'external'\n", encoding="utf-8")
            for cwd in (ROOT, ROOT / "scripts"):
                with self.subTest(cwd=cwd):
                    subprocess.run(
                        [sys.executable, "-B", "-S", "-c", """
import os
before = os.environ["PYTHONPATH"]
import chummer_yaml
import yaml
assert yaml.origin == "external"
data = {"example": {"port": 1234}}
assert chummer_yaml.safe_load(chummer_yaml.safe_dump(data)) == data
assert issubclass(chummer_yaml.YAMLError, Exception)
assert os.environ["PYTHONPATH"] == before
"""],
                        cwd=cwd,
                        env={**os.environ, "PYTHONPATH": external},
                        check=True,
                    )

    def test_checkout_import_works_without_site_packages_or_pythonpath(self):
        env = os.environ.copy()
        env.pop("PYTHONPATH", None)
        subprocess.run(
            [sys.executable, "-B", "-S", "-c", """
import os
from scripts import verify_public_edge_compose_operability as verifier
assert verifier.yaml.safe_load("example: 42") == {"example": 42}
assert "PYTHONPATH" not in os.environ
"""],
            cwd=ROOT,
            env=env,
            check=True,
        )
        subprocess.run(
            [sys.executable, "-B", "-S", str(ROOT / "scripts/verify_public_routes_from_manifest.py"), "--help"],
            cwd=ROOT.parent,
            env=env,
            stdout=subprocess.DEVNULL,
            check=True,
        )
