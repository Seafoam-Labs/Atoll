FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app
ARG GIT_VERSION=2.98.0
ARG GIT_SHA256=e47d8a27b093a7f1c3bb7dd0b11af9a9f187b14b62349033f45e7e3c7ad15725
# Ubuntu 26.04 packages Git 2.53, so build the pinned upstream release instead.
# .NET on Linux validates TLS against the OS trust store; tlsCAFile alone
# leaves the DocumentDB chain untrusted (PartialChain), so the RDS CA bundle
# is also installed system-wide.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        build-essential cargo ca-certificates curl gettext libcurl4-gnutls-dev \
        libexpat1-dev libssl-dev perl rustc zlib1g-dev \
    && curl -fsSL "https://www.kernel.org/pub/software/scm/git/git-${GIT_VERSION}.tar.xz" -o /tmp/git.tar.xz \
    && printf '%s  %s\n' "${GIT_SHA256}" /tmp/git.tar.xz > /tmp/git.tar.xz.sha256 \
    && sha256sum -c /tmp/git.tar.xz.sha256 \
    && tar -xJf /tmp/git.tar.xz -C /tmp \
    && make -C "/tmp/git-${GIT_VERSION}" -j"$(nproc)" NO_TCLTK=1 INSTALL_SYMLINKS=1 INSTALL_STRIP=-s prefix=/usr/local install \
    && rm -rf "/tmp/git-${GIT_VERSION}" /tmp/git.tar.xz \
    && apt-get purge -y --auto-remove \
        build-essential cargo gettext libcurl4-gnutls-dev libexpat1-dev libssl-dev perl rustc zlib1g-dev \
    && apt-get install -y --no-install-recommends libcurl3t64-gnutls libexpat1 perl zlib1g \
    && curl -fsSL https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem -o /app/rds-combined-ca-bundle.pem \
    && cp /app/rds-combined-ca-bundle.pem /usr/local/share/ca-certificates/rds-ca-bundle.crt \
    && update-ca-certificates \
    && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /app/data && chown -R "$APP_UID" /app/data
USER $APP_UID
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_CONFIGURATION=Release
ARG TAILWIND_VERSION=4.3.5
# TARGETARCH is provided by BuildKit: amd64 for x86 runners, arm64 for the
# Graviton CI runners that build the production image.
ARG TARGETARCH
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && tailwind_arch="$(case "$TARGETARCH" in amd64) echo x64 ;; arm64) echo arm64 ;; *) echo "unsupported architecture: $TARGETARCH" >&2; exit 1 ;; esac)" \
    && curl -fsSL "https://github.com/tailwindlabs/tailwindcss/releases/download/v${TAILWIND_VERSION}/tailwindcss-linux-${tailwind_arch}" \
        -o /usr/local/bin/tailwindcss \
    && chmod +x /usr/local/bin/tailwindcss \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY ["Atoll.Api/Atoll.Api.csproj", "Atoll.Api/"]
RUN dotnet restore "Atoll.Api/Atoll.Api.csproj"
COPY . .
WORKDIR "/src/Atoll.Api"
RUN dotnet build "./Atoll.Api.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
# Framework-dependent publish; the build stage already restored obj/.
RUN dotnet publish "./Atoll.Api.csproj" -c $BUILD_CONFIGURATION --no-restore -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY ["LICENSE", "NOTICE", "/app/"]
ENTRYPOINT ["dotnet", "Atoll.Api.dll"]
