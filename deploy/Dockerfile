# Build context is the repository root:
#   docker build -f deploy/Dockerfile -t ignixa-federation .
# Both base images are pinned by digest (the multi-platform index; the tag is kept for readers), and the shipped
# projects restore in locked mode from their committed packages.lock.json, so a release tag fixes every input. To move
# to a newer base, resolve the tag's current digest (docker buildx imagetools inspect <image>:<tag>) and update it here.
FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d AS build
WORKDIR /src

# Restore inputs first so the restore layer is cached until a project file or build config changes.
# .editorconfig is needed because EnforceCodeStyleInBuild reads it.
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig Ignixa.Federation.slnx ./
COPY src/Ignixa.Federation.Core/Ignixa.Federation.Core.csproj src/Ignixa.Federation.Core/packages.lock.json src/Ignixa.Federation.Core/
COPY src/Ignixa.Federation.Shards/Ignixa.Federation.Shards.csproj src/Ignixa.Federation.Shards/packages.lock.json src/Ignixa.Federation.Shards/
COPY src/Ignixa.Federation.Api/Ignixa.Federation.Api.csproj src/Ignixa.Federation.Api/packages.lock.json src/Ignixa.Federation.Api/
RUN dotnet restore src/Ignixa.Federation.Api/Ignixa.Federation.Api.csproj --locked-mode

COPY src/ src/
RUN dotnet publish src/Ignixa.Federation.Api/Ignixa.Federation.Api.csproj \
    -c Release --no-restore -o /app/publish /p:UseAppHost=false

# A release build passes the version it publishes (the release image workflow does, and labels the image with it). The
# build fails unless the published host is that version, the one Directory.Build.props sets, so tag, label and binaries
# agree. Not named VERSION: a build arg is an environment variable in RUN, and MSBuild reads that one as its Version.
ARG RELEASE_VERSION
RUN if [ -n "$RELEASE_VERSION" ] \
      && ! grep -qF "\"Ignixa.Federation.Api/$RELEASE_VERSION\"" /app/publish/Ignixa.Federation.Api.deps.json; then \
      echo "RELEASE_VERSION=$RELEASE_VERSION, but the published host is $(grep -o '"Ignixa.Federation.Api/[^"]*"' /app/publish/Ignixa.Federation.Api.deps.json | head -n 1)" >&2; \
      exit 1; \
    fi

FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30 AS final
LABEL org.opencontainers.image.title="ignixa-federation" \
      org.opencontainers.image.description="Read-only FHIR R4 search federation gateway over multiple FHIR servers" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.source="https://github.com/brendankowitz/fhir-federation-service"
WORKDIR /app
# MIT requires the license text to travel with copies of the software.
COPY LICENSE /app/LICENSE
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# The official .NET images define a non-root user and expose its id as APP_UID; run as it, not root.
USER $APP_UID
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Ignixa.Federation.Api.dll"]
