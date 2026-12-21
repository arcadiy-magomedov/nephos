package app.nephos.keycloak;

import java.net.URI;
import java.time.Instant;
import java.util.List;
import java.util.Map;

import org.keycloak.authentication.actiontoken.execactions.ExecuteActionsActionToken;
import org.keycloak.common.util.Time;
import org.keycloak.models.DefaultActionTokenKey;
import org.keycloak.models.KeycloakSession;
import org.keycloak.models.UserModel;
import org.keycloak.services.managers.AuthenticationManager;

final class PasskeyInvitation {
    private static final String ATTRIBUTE = "nephos.passkey.action";
    private static final String CLIENT = "nephos-ios";
    private static final String REGISTER = "webauthn-register-passwordless";
    private static final int LIFETIME = 300;

    private PasskeyInvitation() {}

    static ExecuteActionsActionToken token(String subject) {
        return new ExecuteActionsActionToken(subject, Math.toIntExact(Time.currentTimeSeconds() + LIFETIME),
                List.of(REGISTER),
                "nephos://oauth/enrolled", CLIENT);
    }

    static Map<String, Object> issue(KeycloakSession session, UserModel user) {
        var realm = session.getContext().getRealm();
        var client = realm.getClientByClientId(CLIENT);
        if (client == null || !client.isEnabled() || !client.isPublicClient()) {
            throw new IllegalStateException("Missing public iOS client");
        }
        URI origin = URI.create(System.getenv("KC_HOSTNAME"));
        if (!"https".equals(origin.getScheme()) || origin.getHost() == null
                || origin.getUserInfo() != null || origin.getQuery() != null
                || origin.getFragment() != null || !origin.getPath().isEmpty()) {
            throw new IllegalStateException("KC_HOSTNAME must be a public HTTPS origin");
        }
        var action = token(user.getId());
        String signed = action.serialize(session, realm, origin);
        String url = origin + "/realms/nephos/login-actions/action-token?key=" + signed + "&client_id=" + CLIENT;
        revoke(session, user);
        // Only the latest revocation key is retained, never the signed bearer link.
        user.setSingleAttribute(ATTRIBUTE, action.serializeKey());
        return Map.of("inviteId", action.getActionVerificationNonce().toString(),
                "expiresAt", Instant.ofEpochSecond(action.getExp()).toString(), "status", "active",
                "qr", Map.of("version", 2, "server", origin.toString(), "enrollment", url));
    }

    static Map<String, String> latest(KeycloakSession session, UserModel user) {
        String key = user.getFirstAttribute(ATTRIBUTE);
        if (key == null) return null;
        var action = DefaultActionTokenKey.from(key);
        long expires = action.getExp();
        String status = expires <= Time.currentTimeSeconds() ? "expired"
                : session.revokedTokens().contains(key) ? "revoked" : "active";
        return Map.of("inviteId", action.getActionVerificationNonce().toString(), "status", status,
                "createdAt", Instant.ofEpochSecond(expires - LIFETIME).toString(),
                "expiresAt", Instant.ofEpochSecond(expires).toString());
    }

    static void revoke(KeycloakSession session, UserModel user) {
        String key = user.getFirstAttribute(ATTRIBUTE);
        if (key == null) return;
        long remaining = DefaultActionTokenKey.from(key).getExp() - Time.currentTimeSeconds();
        if (remaining >= 0) {
            session.revokedTokens().put(key, remaining + AuthenticationManager.CLOCK_SKEW_SECONDS);
        }
    }
}
