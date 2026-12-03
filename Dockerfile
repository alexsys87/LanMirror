# syntax=docker/dockerfile:1
# Headless LanMirror (src/LanMirror.Cli): shares /data over HTTP (8080) and FTP (2121); SFTP (2222) with --sftp.
#   docker run -d --name lanmirror --network host -v /srv/iso:/data:ro ghcr.io/alexsys87/lanmirror
# The build stage runs on the build machine and cross-compiles, so arm64 images need no emulation.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG VERSION=1.0.0
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/LanMirror.Core/LanMirror.Core.csproj src/LanMirror.Core/
COPY src/LanMirror.Cli/LanMirror.Cli.csproj src/LanMirror.Cli/
RUN dotnet restore src/LanMirror.Cli -a $TARGETARCH
COPY src/LanMirror.Core/ src/LanMirror.Core/
COPY src/LanMirror.Cli/ src/LanMirror.Cli/
RUN dotnet publish src/LanMirror.Cli -c Release -f net10.0 -a $TARGETARCH --no-restore --self-contained false \
        -p:Version=$VERSION -p:DebugType=none -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG VERSION=1.0.0
LABEL org.opencontainers.image.title="LanMirror" \
      org.opencontainers.image.description="Share files and folders over HTTP, FTP and SFTP like a Linux mirror" \
      org.opencontainers.image.source="https://github.com/alexsys87/LanMirror" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="$VERSION"
# The server configures its own ports; the base image's default ASP.NET Core port setting does not apply.
ENV ASPNETCORE_HTTP_PORTS=
WORKDIR /app
COPY --from=build /app .
# The shared folder. Mount it read-only; without a mount an empty folder is shared.
WORKDIR /data
EXPOSE 8080 2121 2222 50000-50100
# Non-root user provided by the .NET images.
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/lanmirror.dll", "--pasv", "50000-50100"]
CMD ["/data"]
