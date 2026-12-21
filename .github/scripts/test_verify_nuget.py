import hashlib
import io
import json
import os
import unittest
import zipfile
from unittest.mock import patch

import verify_nuget as check

VERSION = "1.2.3-preview.4"
COMMIT = "a" * 40
REPO = "yutat23/denbun"


def archive(entries):
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w") as z:
        for name, contents in entries.items():
            z.writestr(name, contents)
    return data.getvalue()


def package(name, commit=COMMIT, **extra):
    manifest = f"""<package xmlns="urn:test"><metadata>
        <id>{name}</id><version>{VERSION}</version><repository commit="{commit}"/>
    </metadata></package>"""
    return archive({name + ".nuspec": manifest, **extra})


FILES = {f"{name}.{VERSION}.nupkg": package(name) for name in check.IDS}
BUNDLE = archive(FILES)


class VerifyNuGetTests(unittest.TestCase):
    def setUp(self):
        self.run_info = dict(path=".github/workflows/ci.yml", event="push", head_branch="main",
                             head_repository={"full_name": REPO}, status="completed",
                             conclusion="success", head_sha=COMMIT, run_attempt=2)
        self.artifact = dict(id=11, name=f"verified-nuget-{COMMIT}-2", expired=False,
                             digest="sha256:" + hashlib.sha256(BUNDLE).hexdigest())

    def ci_result(self):
        responses = [json.dumps(self.run_info), json.dumps({"artifacts": [self.artifact]}), BUNDLE]
        with patch.dict(os.environ, GITHUB_REPOSITORY=REPO), patch.object(check, "github", side_effect=responses):
            return check.verified_artifact("123")

    def test_only_successful_main_ci_push_is_accepted(self):
        self.assertEqual(self.ci_result(), (11, COMMIT, BUNDLE))
        for field, value in [("path", "other.yml"), ("event", "pull_request"), ("head_branch", "topic"),
                             ("conclusion", "failure"), ("status", "in_progress"),
                             ("head_repository", {"full_name": "someone/denbun"})]:
            with self.subTest(field=field), patch.dict(self.run_info, {field: value}), self.assertRaises(ValueError):
                self.ci_result()

    def test_reject_wrong_attempt_candidate_expiry_and_digest(self):
        for field, value in [("name", f"verified-nuget-{COMMIT}-1"), ("name", "candidate-2"),
                             ("expired", True), ("digest", "unexpected")]:
            with self.subTest(field=field), patch.dict(self.artifact, {field: value}), self.assertRaises(ValueError):
                self.ci_result()

    def test_publish_missing_packages_in_dependency_order(self):
        with patch.object(check, "published_package", return_value=None):
            self.assertEqual(check.verify(BUNDLE, VERSION, COMMIT), list(FILES))
        signed = [package(name, **{".signature.p7s": b"signature"}) for name in check.IDS]
        with patch.object(check, "published_package", side_effect=signed):
            self.assertEqual(check.verify(BUNDLE, VERSION, COMMIT), [])
        with patch.object(check, "published_package", side_effect=[signed[0], None, None]):
            self.assertEqual(check.verify(BUNDLE, VERSION, COMMIT), list(FILES)[1:])

    def test_reject_wrong_version_extra_file_commit_or_different_published_contents(self):
        with patch.object(check, "published_package", return_value=None):
            for data, version, commit in [(BUNDLE, "1.2.3", COMMIT), (archive(dict(FILES, extra=b"")), VERSION, COMMIT),
                                          (BUNDLE, VERSION, "b" * 40)]:
                with self.assertRaises(ValueError):
                    check.verify(data, version, commit)
        with patch.object(check, "published_package", return_value=package("Denbun", **{"README.md": "different"})):
            with self.assertRaises(ValueError):
                check.verify(BUNDLE, VERSION, COMMIT)
