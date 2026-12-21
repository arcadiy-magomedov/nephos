package app.nephos.keycloak;

import java.util.List;
import org.keycloak.models.KeycloakSession;
import org.keycloak.provider.ProviderConfigProperty;
import org.keycloak.services.clientpolicy.ClientPolicyContext;
import org.keycloak.services.clientpolicy.ClientPolicyVote;
import org.keycloak.services.clientpolicy.condition.AbstractClientPolicyConditionProviderFactory;
import org.keycloak.services.clientpolicy.condition.AnyClientCondition;
import org.keycloak.services.clientpolicy.context.ClientModelContext;

// Keycloak's DPoP executor otherwise also requires a proof on bearer UserInfo requests.
public final class IosTokenEndpointConditionFactory extends AbstractClientPolicyConditionProviderFactory {
    @Override public String getId() { return "nephos-ios-token-endpoints"; }
    @Override public String getHelpText() { return "Nephos iOS code redemption, refresh and revocation only."; }
    @Override public List<ProviderConfigProperty> getConfigProperties() { return List.of(); }

    @Override public AnyClientCondition create(KeycloakSession session) {
        return new AnyClientCondition(session) {
            @Override public String getProviderId() { return IosTokenEndpointConditionFactory.this.getId(); }

            @Override public ClientPolicyVote applyPolicy(ClientPolicyContext context) {
                return switch (context.getEvent()) {
                    case TOKEN_REQUEST, TOKEN_REFRESH, TOKEN_REVOKE ->
                            context instanceof ClientModelContext request && request.getClient() != null
                                    && "nephos-ios".equals(request.getClient().getClientId())
                                    ? ClientPolicyVote.YES : ClientPolicyVote.NO;
                    default -> ClientPolicyVote.NO;
                };
            }
        };
    }
}
