import unittest

from release_version import select_version


class SelectVersion(unittest.TestCase):
    def test_first_release_is_1_0_0(self):
        self.assertEqual(select_version("", ""), "1.0.0")
        self.assertEqual(select_version("", "1.0.0"), "1.0.0")

    def test_patch_bump_by_default(self):
        self.assertEqual(select_version("v1.0.0", ""), "1.0.1")
        self.assertEqual(select_version("v1.4.9", "", "docs,bug"), "1.4.10")

    def test_labels_bump_minor_and_major(self):
        self.assertEqual(select_version("v1.4.9", "", "release:minor"), "1.5.0")
        self.assertEqual(select_version("v1.4.9", "", "release:major"), "2.0.0")
        self.assertEqual(select_version("v1.4.9", "", "release:minor,release:major"), "2.0.0")

    def test_critical_label_does_not_change_the_number(self):
        self.assertEqual(select_version("v1.0.0", "", "release:critical"), "1.0.1")

    def test_explicit_version_must_increase(self):
        self.assertEqual(select_version("v1.0.0", "1.2.0"), "1.2.0")
        with self.assertRaises(ValueError):
            select_version("v1.2.0", "1.2.0")
        with self.assertRaises(ValueError):
            select_version("v1.2.0", "1.1.9")

    def test_rejects_malformed_input(self):
        for bad in ("1.2", "1.2.3-beta", "01.2.3", "a.b.c"):
            with self.assertRaises(ValueError):
                select_version("v1.0.0", bad)
        with self.assertRaises(ValueError):
            select_version("1.0.0", "")


if __name__ == "__main__":
    unittest.main()
