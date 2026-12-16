from __future__ import annotations

import unittest
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


class BrowserSurfaceProxyTimeoutProjectSelectionTests(unittest.TestCase):
    def test_api_subset_includes_contact_form_tickets(self) -> None:
        project = ET.parse(ROOT / "Chummer.Run.Api" / "Chummer.Run.Api.csproj")
        tickets = [
            item
            for group in project.getroot().findall("ItemGroup")
            if group.get("Condition") == "'$(RunBrowserSurfaceProxyTimeoutApiOnly)' == 'true'"
            for item in group.findall("Compile")
            if item.get("Include", "").replace("\\", "/") == "Services/ContactFormTickets.cs"
        ]

        self.assertEqual(len(tickets), 1)
        self.assertIsNone(tickets[0].get("Condition"))
