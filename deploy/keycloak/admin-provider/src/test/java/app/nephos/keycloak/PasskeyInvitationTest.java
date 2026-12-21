package app.nephos.keycloak;

import java.util.List;
import java.util.UUID;

import org.junit.jupiter.api.Test;
import org.keycloak.authentication.actiontoken.execactions.ExecuteActionsActionToken;
import org.keycloak.common.util.Time;
import org.keycloak.models.DefaultActionTokenKey;
import org.keycloak.util.JsonSerialization;

import static org.junit.jupiter.api.Assertions.*;

class PasskeyInvitationTest {
    @Test
    void actionSurvivesKeycloakSerializationWithoutRequiringProfileSetup() throws Exception {
        String subject = UUID.randomUUID().toString();
        long now = Time.currentTimeSeconds();
        var token = PasskeyInvitation.token(subject);
        var decoded = JsonSerialization.readValue(JsonSerialization.writeValueAsBytes(token),
                ExecuteActionsActionToken.class);
        assertEquals(subject, decoded.getUserId());
        assertEquals("nephos-ios", decoded.getIssuedFor());
        assertEquals("nephos://oauth/enrolled", decoded.getRedirectUri());
        assertEquals(List.of("webauthn-register-passwordless"), decoded.getRequiredActions());
        assertTrue(decoded.getExp() >= now + 300 && decoded.getExp() <= Time.currentTimeSeconds() + 300);
        assertEquals(token.serializeKey(), decoded.serializeKey());
    }

    @Test
    void replacingInvitationCreatesIndependentRevocationKey() {
        String subject = UUID.randomUUID().toString();
        var first = PasskeyInvitation.token(subject);
        var replacement = PasskeyInvitation.token(subject);
        assertNotEquals(first.serializeKey(), replacement.serializeKey());
        var key = DefaultActionTokenKey.from(replacement.serializeKey());
        assertEquals(subject, key.getUserId());
        assertEquals(replacement.getActionVerificationNonce(), key.getActionVerificationNonce());
    }
}
