package app.nephos.keycloak;

import org.keycloak.Config;
import org.keycloak.models.KeycloakSession;
import org.keycloak.models.KeycloakSessionFactory;
import org.keycloak.models.utils.KeycloakModelUtils;
import org.keycloak.models.utils.PostMigrationEvent;
import org.keycloak.services.resource.RealmResourceProvider;
import org.keycloak.services.resource.RealmResourceProviderFactory;

public final class NephosAdminResourceFactory implements RealmResourceProviderFactory {
    @Override public String getId() { return "nephos-admin"; }
    @Override public RealmResourceProvider create(KeycloakSession session) {
        return new NephosAdminResource(session);
    }
    @Override public void init(Config.Scope config) {}
    @Override public void postInit(KeycloakSessionFactory factory) {
        factory.register(event -> {
            if (event instanceof PostMigrationEvent) {
                KeycloakModelUtils.runJobInTransaction(factory, NephosAdminResource::migrateCounters);
            }
        });
    }
    @Override public void close() {}
}
