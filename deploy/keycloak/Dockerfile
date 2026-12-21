FROM maven:3.9-eclipse-temurin-21 AS provider-build
WORKDIR /provider
COPY deploy/keycloak/admin-provider/pom.xml .
COPY deploy/keycloak/admin-provider/src ./src
RUN --mount=type=cache,target=/root/.m2 mvn -B -ntp verify

FROM quay.io/keycloak/keycloak:26.8.1
ENV KC_DB=postgres KC_HEALTH_ENABLED=true KC_METRICS_ENABLED=true
COPY --from=provider-build /provider/target/nephos-keycloak-admin-provider.jar /opt/keycloak/providers/
RUN /opt/keycloak/bin/kc.sh build
