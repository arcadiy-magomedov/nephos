import copy
import importlib.util
import unittest
from pathlib import Path

SPEC = importlib.util.spec_from_file_location("admin_bootstrap", Path(__file__).with_name("admin-bootstrap.py"))
bootstrap = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bootstrap)


class MobilePolicyUpgradeTests(unittest.TestCase):
    def test_existing_realm_upgrade_is_idempotent_and_preserves_unrelated_configuration(self):
        base = "/admin/realms/nephos"
        mobile = base + "/clients/mobile"
        flows = base + "/authentication/flows"
        executions = flows + "/nephos-passkeys-v2/executions"
        legacy = {"name": "nephos-persistent-login"}
        state = {
            base: {
                "displayName": "Existing realm",
                "eventsListeners": ["other", "nephos-enrollment"],
                "registrationAllowed": True,
                "offlineSessionIdleTimeout": 0,
                "revokeRefreshToken": True,
            },
            base + "/client-policies/profiles": {"profiles": [{"name": "other", "executors": []}, legacy]},
            base + "/client-policies/policies": {"policies": [{"name": "other", "enabled": False}, legacy]},
            base + "/client-scopes": [{"id": name, "name": name} for name in ("basic", "profile", "offline_access")],
            base + "/users/profile": {
                "attributes": [
                    {"name": name, "required": {"roles": ["user"]}}
                    for name in ("username", "email", "firstName", "lastName")
                ]
            },
            base + "/clients?clientId=nephos-ios": [{"id": "mobile"}],
            flows: [{"alias": "nephos-passkeys"}],
            executions: [],
            mobile + "/user-sessions?max=100": [{"id": "online"}],
            mobile + "/offline-sessions?max=100": [{"id": "offline"}],
            mobile: {
                "id": "mobile",
                "clientId": "nephos-ios",
                "enabled": True,
                "attributes": {
                    "nephos.qr.dpop.required": "true",
                    "dpop.bound.access.tokens": "true",
                    "unrelated": "preserved",
                    "client.offline.session.idle.timeout": "86400",
                    "client.offline.session.max.lifespan": "86400",
                },
            },
        }

        def call(path, data=None, token=None, method=None):
            self.assertEqual(token, "admin")
            if path == mobile:
                self.assertNotIn(legacy, state[base + "/client-policies/policies"]["policies"])
            if method == "DELETE":
                self.assertFalse(state[mobile]["enabled"])
                if path == base + "/sessions/online?isOffline=false":
                    state[mobile + "/user-sessions?max=100"].clear()
                elif path == base + "/sessions/offline?isOffline=true":
                    state[mobile + "/offline-sessions?max=100"].clear()
                else:
                    self.fail("Unexpected logout: " + path)
                return
            if method == "PUT" and "-client-scopes/" in path:
                state[path] = True
                return
            if path == flows and data:
                state[path].append(data)
                return
            if path == executions + "/execution":
                state[executions].append({"id": "new", "providerId": data["provider"], "requirement": "DISABLED"})
                return
            self.assertIn(path, state)
            if method == "PUT":
                if path == executions:
                    state[path][0].update(data)
                elif path == mobile:
                    for key, value in data.pop("attributes", {}).items():
                        if value:
                            state[path]["attributes"][key] = value
                        else:
                            state[path]["attributes"].pop(key, None)
                    state[path].update(data)
                else:
                    state[path].update(copy.deepcopy(data))
            else:
                self.assertIsNone(data)
                return copy.deepcopy(state[path])

        bootstrap.configure_mobile_policy(call, "admin")
        for kind in ("user", "offline"):
            sessions = state[mobile + f"/{kind}-sessions?max=100"]
            self.assertEqual(sessions, [])
            sessions.append({"id": "new-login"})
        first = copy.deepcopy(state)
        bootstrap.configure_mobile_policy(call, "admin")
        self.assertEqual(state, first)
        self.assertEqual(state[base]["displayName"], "Existing realm")
        self.assertFalse(state[base]["registrationAllowed"])
        self.assertFalse(state[base]["resetPasswordAllowed"])
        attributes = state[base + "/users/profile"]["attributes"]
        self.assertEqual([item["name"] for item in attributes if "required" in item], ["username"])
        self.assertEqual(state[base]["eventsListeners"], ["other", "jboss-logging"])
        self.assertEqual(state[base]["browserFlow"], "nephos-passkeys-v2")
        self.assertEqual(state[executions][0]["requirement"], "REQUIRED")
        self.assertEqual(state[executions][0]["providerId"], "webauthn-authenticator-passwordless")
        self.assertTrue(state[mobile]["enabled"])
        self.assertTrue(state[mobile]["standardFlowEnabled"])
        self.assertFalse(state[mobile]["directAccessGrantsEnabled"])
        self.assertCountEqual(state[mobile]["redirectUris"], ["nephos://oauth/callback", "nephos://oauth/enrolled"])
        self.assertTrue(state[mobile + "/optional-client-scopes/offline_access"])
        self.assertTrue(state[mobile + "/default-client-scopes/profile"])
        self.assertEqual(state[base]["offlineSessionIdleTimeout"], 180 * 24 * 60 * 60)
        self.assertFalse(state[base]["revokeRefreshToken"])
        self.assertFalse(state[base]["offlineSessionMaxLifespanEnabled"])
        for collection in ("profiles", "policies"):
            items = state[base + "/client-policies/" + collection][collection]
            self.assertEqual([item["name"] for item in items], ["other", "nephos-ios-refresh-binding"])
        executor = state[base + "/client-policies/profiles"]["profiles"][1]["executors"][0]
        self.assertEqual(executor["executor"], "dpop-bind-enforcer")
        self.assertTrue(executor["configuration"]["allow-only-refresh-token-binding"])
        attributes = state[base + "/clients/mobile"]["attributes"]
        self.assertEqual(attributes["unrelated"], "preserved")
        self.assertEqual(attributes["pkce.code.challenge.method"], "S256")
        self.assertNotIn("nephos.qr.dpop.required", attributes)
        self.assertNotIn("dpop.bound.access.tokens", attributes)
        self.assertNotIn("client.offline.session.idle.timeout", attributes)
        self.assertNotIn("client.offline.session.max.lifespan", attributes)

    def test_unconfirmed_session_deletion_stops_upgrade(self):
        def call(path, data=None, token=None, method=None):
            if not method:
                return [{"id": "still-present"}]

        with self.assertRaisesRegex(RuntimeError, "revocation"):
            bootstrap.revoke_mobile_sessions(call, "admin", "/clients/mobile")


if __name__ == "__main__":
    unittest.main()
