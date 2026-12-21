package app.nephos.keycloak;

import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.time.Instant;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.stream.Stream;

import com.fasterxml.jackson.core.type.TypeReference;
import jakarta.persistence.EntityManager;
import jakarta.ws.rs.BadRequestException;
import jakarta.ws.rs.Consumes;
import jakarta.ws.rs.DELETE;
import jakarta.ws.rs.DefaultValue;
import jakarta.ws.rs.GET;
import jakarta.ws.rs.NotAuthorizedException;
import jakarta.ws.rs.NotFoundException;
import jakarta.ws.rs.POST;
import jakarta.ws.rs.PUT;
import jakarta.ws.rs.Path;
import jakarta.ws.rs.PathParam;
import jakarta.ws.rs.Produces;
import jakarta.ws.rs.QueryParam;
import jakarta.ws.rs.core.Context;
import jakarta.ws.rs.core.HttpHeaders;
import jakarta.ws.rs.core.MediaType;
import jakarta.ws.rs.core.Response;
import org.keycloak.connections.jpa.JpaConnectionProvider;
import org.keycloak.models.KeycloakSession;
import org.keycloak.models.RealmModel;
import org.keycloak.models.UserModel;
import org.keycloak.models.UserSessionModel;
import org.keycloak.services.resource.RealmResourceProvider;
import org.keycloak.util.JsonSerialization;

@Produces(MediaType.APPLICATION_JSON)
public final class NephosAdminResource implements RealmResourceProvider {
    private static final String REVISION = "nephos.revision";
    private static final String EPOCH = "nephos.epoch";
    private static final String PROVISION_COMMAND = "nephos.provision.command";
    private static final String PROVISION_HASH = "nephos.provision.hash";
    private static final String PASSKEY = "webauthn-passwordless";
    private final KeycloakSession session;
    private final RealmModel realm;

    NephosAdminResource(KeycloakSession session) {
        this.session = session;
        realm = session.getContext().getRealm();
    }

    @Override public Object getResource() { return this; }
    @Override public void close() {}

    private void auth(HttpHeaders headers) {
        String expected = System.getenv("IDENTITY_ADMIN_SERVICE_KEY");
        String provided = headers.getHeaderString("X-Nephos-Identity-Service-Key");
        if (!"nephos".equals(realm.getName()) || expected == null || expected.length() < 32
                || provided == null || !MessageDigest.isEqual(expected.getBytes(StandardCharsets.UTF_8),
                        provided.getBytes(StandardCharsets.UTF_8))) {
            throw new NotAuthorizedException("identity-service");
        }
    }

    private EntityManager em() {
        return session.getProvider(JpaConnectionProvider.class).getEntityManager();
    }

    static void migrateCounters(KeycloakSession session) {
        var realm = session.realms().getRealmByName("nephos");
        if (realm == null || realm.getAttribute("nephos.countersMigrated", false)) return;
        session.getContext().setRealm(realm);
        var em = session.getProvider(JpaConnectionProvider.class).getEntityManager();
        var tables = em.createNativeQuery("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES"
                + " WHERE TABLE_SCHEMA = CURRENT_SCHEMA AND LOWER(TABLE_NAME) = 'nephos_enrollment'")
                .getResultList();
        if (tables.isEmpty()) return;
        // Lock each user before reading its attributes; preserve any newer counter on a retried upgrade.
        var rows = em.createNativeQuery("SELECT u.ID, e.PAYLOAD FROM USER_ENTITY u JOIN NEPHOS_ENROLLMENT e"
                + " ON u.ID = e.SUBJECT_ID WHERE u.REALM_ID = :realm AND e.KIND = 'user'"
                + " ORDER BY u.ID FOR UPDATE").setParameter("realm", realm.getId()).getResultList();
        for (Object row : rows) {
            var fields = (Object[]) row;
            var user = session.users().getUserById(realm, fields[0].toString());
            try {
                var counters = JsonSerialization.readValue(fields[1].toString(),
                        new TypeReference<Map<String, Long>>() {});
                restoreCounter(user, REVISION, counters.get("revision"));
                restoreCounter(user, EPOCH, counters.get("epoch"));
            } catch (IOException invalid) {
                throw new IllegalStateException("Invalid legacy authorization counters", invalid);
            }
        }
        realm.setAttribute("nephos.countersMigrated", "true");
    }

    private static void restoreCounter(UserModel user, String attribute, Long legacy) {
        if (legacy == null || legacy < 0) throw new IllegalStateException("Missing or invalid " + attribute);
        user.setSingleAttribute(attribute, Long.toString(Math.max(legacy, counter(user, attribute))));
    }

    private static String uuid(Object value) {
        try {
            if (value instanceof String text && UUID.fromString(text).toString().equals(text)) return text;
        } catch (IllegalArgumentException invalid) {
            throw new BadRequestException("invalid_request", invalid);
        }
        throw new BadRequestException("invalid_request");
    }

    private static Map<String, Object> input(InputStream body) {
        try {
            byte[] bytes = body.readNBytes(4097);
            if (bytes.length > 4096) throw new BadRequestException("invalid_request");
            var data = JsonSerialization.readValue(bytes, new TypeReference<Map<String, Object>>() {});
            if (data == null) throw new BadRequestException("invalid_request");
            return data;
        } catch (IOException invalid) {
            throw new BadRequestException("invalid_request", invalid);
        }
    }

    private static Response response(int status, Object body) {
        return Response.status(status).entity(body).header("Cache-Control", "no-store").build();
    }

    private static Response failure(int status, String error) {
        return response(status, Map.of("error", error));
    }

    private UserModel user(String subject, boolean lock) {
        uuid(subject);
        if (lock) {
            // Serialize revision checks and invite replacement on the existing Keycloak row.
            em().createNativeQuery("SELECT ID FROM USER_ENTITY WHERE REALM_ID = :realm AND ID = :id FOR UPDATE")
                    .setParameter("realm", realm.getId()).setParameter("id", subject).getResultList();
        }
        UserModel user = session.users().getUserById(realm, subject);
        if (user == null || user.getServiceAccountClientLink() != null) {
            throw new NotFoundException(failure(404, "user_not_found"));
        }
        return user;
    }

    private static long counter(UserModel user, String name) {
        String value = user.getFirstAttribute(name);
        return value == null ? 0 : Long.parseLong(value);
    }

    private static void increment(UserModel user, String name) {
        user.setSingleAttribute(name, Long.toString(counter(user, name) + 1));
    }

    private static Map<String, Object> identity(UserModel user) {
        Map<String, Object> result = new LinkedHashMap<>();
        result.put("subject", user.getId());
        result.put("login", user.getUsername());
        result.put("displayName", user.getFirstName() == null ? user.getUsername() : user.getFirstName());
        result.put("enabled", user.isEnabled());
        result.put("revision", counter(user, REVISION));
        result.put("epoch", counter(user, EPOCH));
        result.put("commandId", user.getFirstAttribute(PROVISION_COMMAND));
        return result;
    }

    @PUT @Path("users/{subject}/provision") @Consumes(MediaType.APPLICATION_JSON)
    public Response provision(@PathParam("subject") String subject, InputStream body, @Context HttpHeaders headers) {
        auth(headers);
        uuid(subject);
        var data = input(body);
        String command = uuid(data.get("commandId"));
        if (!(data.get("requestHash") instanceof String hash) || !hash.matches("[a-f0-9]{64}")
                || !(data.get("login") instanceof String login) || !login.matches("[a-z0-9][a-z0-9._-]{0,63}")
                || !(data.get("displayName") instanceof String display) || display.isBlank() || display.length() > 100) {
            return failure(400, "invalid_request");
        }
        UserModel existing = session.users().getUserById(realm, subject);
        if (existing != null) {
            if (!command.equals(existing.getFirstAttribute(PROVISION_COMMAND))
                    || !hash.equals(existing.getFirstAttribute(PROVISION_HASH))
                    || !login.equals(existing.getUsername())) return failure(409, "identity_conflict");
            return response(200, identity(existing));
        }
        if (session.users().getUserByUsername(realm, login) != null) return failure(409, "login_conflict");
        try (var matches = session.users().searchForUserByUserAttributeStream(realm, PROVISION_COMMAND, command)) {
            if (matches.findAny().isPresent()) return failure(409, "command_conflict");
        }
        UserModel created = session.users().addUser(realm, subject, login, false, false);
        created.grantRole(realm.getRole("offline_access"));
        created.setEnabled(false);
        created.setFirstName(display);
        created.setSingleAttribute(PROVISION_COMMAND, command);
        created.setSingleAttribute(PROVISION_HASH, hash);
        increment(created, REVISION);
        return response(201, identity(created));
    }

    @GET @Path("users/{subject}")
    public Response get(@PathParam("subject") String subject, @Context HttpHeaders headers) {
        auth(headers);
        return response(200, identity(user(subject, false)));
    }

    @GET @Path("users")
    public Response users(@QueryParam("cursor") String cursor, @QueryParam("limit") @DefaultValue("100") int limit,
                          @Context HttpHeaders headers) {
        auth(headers);
        if (limit < 1 || limit > 200) return failure(400, "invalid_request");
        String after = cursor == null || cursor.isEmpty() ? "" : uuid(cursor);
        String filter = " FROM USER_ENTITY WHERE REALM_ID = :realm AND SERVICE_ACCOUNT_CLIENT_LINK IS NULL";
        var ids = em().createNativeQuery("SELECT ID" + filter + " AND ID > :after ORDER BY ID")
                .setParameter("realm", realm.getId()).setParameter("after", after).setMaxResults(limit + 1).getResultList();
        var result = new ArrayList<Map<String, Object>>();
        for (Object id : ids.subList(0, Math.min(limit, ids.size()))) {
            UserModel user = session.users().getUserById(realm, id.toString());
            if (user != null) result.add(identity(user));
        }
        long total = ((Number) em().createNativeQuery("SELECT COUNT(*)" + filter)
                .setParameter("realm", realm.getId()).getSingleResult()).longValue();
        var page = new LinkedHashMap<String, Object>();
        page.put("items", result);
        page.put("total", total);
        page.put("nextCursor", ids.size() > limit ? ids.get(limit - 1).toString() : null);
        return response(200, page);
    }

    @PUT @Path("users/{subject}/profile") @Consumes(MediaType.APPLICATION_JSON)
    public Response profile(@PathParam("subject") String subject, InputStream body, @Context HttpHeaders headers) {
        return mutate(subject, body, headers, false);
    }

    @PUT @Path("users/{subject}/access") @Consumes(MediaType.APPLICATION_JSON)
    public Response access(@PathParam("subject") String subject, InputStream body, @Context HttpHeaders headers) {
        return mutate(subject, body, headers, true);
    }

    private Response mutate(String subject, InputStream body, HttpHeaders headers, boolean access) {
        auth(headers);
        var data = input(body);
        String command = uuid(data.get("commandId"));
        UserModel user = user(subject, true);
        String attribute = access ? "nephos.access.command" : "nephos.profile.command";
        if (!(data.get("expectedRevision") instanceof Number expected)) return failure(409, "revision_conflict");
        if (command.equals(user.getFirstAttribute(attribute))) {
            boolean same = access ? Boolean.valueOf(user.isEnabled()).equals(data.get("enabled"))
                    : user.getFirstName() != null && user.getFirstName().equals(data.get("displayName"));
            return same ? response(200, identity(user)) : failure(409, "command_conflict");
        }
        if (expected.longValue() != counter(user, REVISION)) return failure(409, "revision_conflict");
        if (access) {
            if (!(data.get("enabled") instanceof Boolean enabled)) return failure(400, "invalid_request");
            user.setEnabled(enabled);
            if (!enabled) {
                increment(user, EPOCH);
                PasskeyInvitation.revoke(session, user);
                session.sessions().removeUserSessions(realm, user);
                try (var offline = session.sessions().getOfflineUserSessionsStream(realm, user)) {
                    offline.toList().forEach(item -> session.sessions().removeOfflineUserSession(realm, item));
                }
            }
        } else {
            if (!(data.get("displayName") instanceof String display) || display.isBlank() || display.length() > 100) {
                return failure(400, "invalid_request");
            }
            user.setFirstName(display);
        }
        increment(user, REVISION);
        user.setSingleAttribute(attribute, command);
        return response(200, identity(user));
    }

    @POST @Path("users/{subject}/invitations")
    public Response issue(@PathParam("subject") String subject, @Context HttpHeaders headers) {
        auth(headers);
        var user = user(subject, true);
        if (!user.isEnabled()) return failure(409, "user_disabled");
        if (user.credentialManager().isConfiguredFor(PASSKEY)) return failure(409, "passkey_registered");
        return response(200, PasskeyInvitation.issue(session, user));
    }

    @GET @Path("users/{subject}/invitations")
    public Response list(@PathParam("subject") String subject, @Context HttpHeaders headers) {
        auth(headers);
        var latest = PasskeyInvitation.latest(session, user(subject, false));
        return response(200, Map.of("invitations", latest == null ? List.of() : List.of(latest)));
    }

    @DELETE @Path("users/{subject}/invitations/{invite}")
    public Response cancel(@PathParam("subject") String subject, @PathParam("invite") String invite,
                           @Context HttpHeaders headers) {
        auth(headers);
        var user = user(subject, true);
        var latest = PasskeyInvitation.latest(session, user);
        if (latest == null || !invite.equals(latest.get("inviteId"))) return failure(404, "invite_not_found");
        PasskeyInvitation.revoke(session, user);
        return response(200, PasskeyInvitation.latest(session, user));
    }

    @GET @Path("users/{subject}/devices")
    public Response devices(@PathParam("subject") String subject, @Context HttpHeaders headers) {
        auth(headers);
        var user = user(subject, false);
        var sessions = new LinkedHashMap<String, Map<String, Object>>();
        try (Stream<UserSessionModel> online = session.sessions().getUserSessionsStream(realm, user);
             Stream<UserSessionModel> offline = session.sessions().getOfflineUserSessionsStream(realm, user)) {
            Stream.concat(online, offline).forEach(item -> sessions.put(item.getId(), Map.of(
                    "id", item.getId(), "name", "Browser / passkey",
                    "lastAccess", Instant.ofEpochSecond(item.getLastSessionRefresh()).toString())));
        }
        return response(200, Map.of("devices", sessions.values(),
                "hasPasskey", user.credentialManager().isConfiguredFor(PASSKEY)));
    }

    @DELETE @Path("users/{subject}/devices/{sessionId}")
    public Response revokeDevice(@PathParam("subject") String subject, @PathParam("sessionId") String id,
                                 @Context HttpHeaders headers) {
        auth(headers);
        var user = user(subject, true);
        var online = session.sessions().getUserSession(realm, id);
        var offline = session.sessions().getOfflineUserSession(realm, id);
        if ((online == null && offline == null) || (online != null && !user.equals(online.getUser()))
                || (offline != null && !user.equals(offline.getUser()))) return failure(404, "device_not_found");
        if (online != null) session.sessions().removeUserSession(realm, online);
        if (offline != null) session.sessions().removeOfflineUserSession(realm, offline);
        return Response.noContent().build();
    }
}
