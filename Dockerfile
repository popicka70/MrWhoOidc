# syntax=docker/dockerfile:1

# Build stage: Restore dependencies and build the application
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy solution and project files first for better layer caching
COPY MrWhoOidc.slnx ./
COPY Directory.Packages.props ./
COPY MrWhoOidc.WebAuth/MrWhoOidc.WebAuth.csproj MrWhoOidc.WebAuth/
COPY MrWhoOidc.Auth/MrWhoOidc.Auth.csproj MrWhoOidc.Auth/
COPY MrWhoOidc.ServiceDefaults/MrWhoOidc.ServiceDefaults.csproj MrWhoOidc.ServiceDefaults/
COPY MrWhoOidc.Security/MrWhoOidc.Security.csproj MrWhoOidc.Security/
COPY externals/isopoh/lib/Isopoh.Cryptography.SecureArray/Isopoh.Cryptography.SecureArray.csproj externals/isopoh/lib/Isopoh.Cryptography.SecureArray/
COPY externals/isopoh/lib/Isopoh.Cryptography.Blake2b/Isopoh.Cryptography.Blake2b.csproj externals/isopoh/lib/Isopoh.Cryptography.Blake2b/
COPY externals/isopoh/lib/Isopoh.Cryptography.Argon2/Isopoh.Cryptography.Argon2.csproj externals/isopoh/lib/Isopoh.Cryptography.Argon2/
# Vendored build environment: must exist at restore time (CPM opt-out + analyzer removal)
COPY externals/isopoh/Directory.Packages.props externals/isopoh/
COPY externals/isopoh/Directory.Build.targets externals/isopoh/

# Restore dependencies
RUN dotnet restore "MrWhoOidc.WebAuth/MrWhoOidc.WebAuth.csproj"

# Copy remaining source code
COPY MrWhoOidc.WebAuth/ MrWhoOidc.WebAuth/
COPY MrWhoOidc.Auth/ MrWhoOidc.Auth/
COPY MrWhoOidc.ServiceDefaults/ MrWhoOidc.ServiceDefaults/
COPY MrWhoOidc.Security/ MrWhoOidc.Security/
COPY externals/ externals/

# Build and publish the application
RUN dotnet publish "MrWhoOidc.WebAuth/MrWhoOidc.WebAuth.csproj" \
    -c Release \
    -o /app/publish \
    -p:UseAppHost=false \
    --no-restore

# Runtime stage: Use Ubuntu noble image with full globalization support
# Note: Chiseled images don't include ICU libraries needed for culture-specific formatting
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS final

# Add OCI labels for metadata
LABEL org.opencontainers.image.title="MrWhoOidc" \
      org.opencontainers.image.description="OpenID Connect Provider with multi-tenancy and IdP chaining support" \
      org.opencontainers.image.vendor="MrWhoOidc Project" \
      org.opencontainers.image.authors="Pavel Opicka" \
      org.opencontainers.image.source="https://github.com/popicka70/MrWhoOidc" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.documentation="https://github.com/popicka70/MrWhoOidc/blob/main/README.md"

# Create non-root user for security
# Note: Chiseled images already run as non-root by default (app user, UID 1654)
WORKDIR /app

# Kerberos/GSSAPI is required by some ASP.NET authentication paths and avoids a noisy
# startup warning about the missing libgssapi_krb5.so.2 runtime dependency.
# curl is required for the container HEALTHCHECK below.
RUN apt-get update \
  && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl \
  && rm -rf /var/lib/apt/lists/*

# Copy published application from build stage
COPY --from=build /app/publish .
COPY LICENSE NOTICE ./

# Expose HTTPS port (HTTP port 8080 is exposed by base image)
EXPOSE 8443

# Set environment for production
ENV ASPNETCORE_URLS=https://+:8443;http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
  DOTNET_RUNNING_IN_CONTAINER=true \
  DOTNET_GCHeapHardLimitPercent=75 \
  DOTNET_GCConserveMemory=1

# Run as non-root user (already default in chiseled image)
USER $APP_UID

# Healthcheck: verify the OIDC discovery endpoint responds over HTTPS.
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=5 \
  CMD curl -fsS https://localhost:8443/.well-known/openid-configuration -k -o /dev/null || exit 1

ENTRYPOINT ["dotnet", "MrWhoOidc.WebAuth.dll"]
