# Altivy Pocket Relay. Compativel com podman build e docker build (-f Containerfile).
#
# BASE_IMAGE define onde rodam as ferramentas do agente (Bash, git...) nas sessoes do Claude Code:
# o padrao (SDK .NET, Debian) traz git, curl e bash. Para usar somente o Agent Host, a imagem
# runtime e menor: --build-arg BASE_IMAGE=mcr.microsoft.com/dotnet/runtime:10.0
ARG BASE_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json NuGet.config Directory.Build.props Directory.Packages.props .editorconfig ./
# Somente os .csproj primeiro, para o restore ficar em cache entre builds.
COPY src/Altivy.PocketRelay.Domain/Altivy.PocketRelay.Domain.csproj src/Altivy.PocketRelay.Domain/
COPY src/Altivy.PocketRelay.Application/Altivy.PocketRelay.Application.csproj src/Altivy.PocketRelay.Application/
COPY src/Altivy.PocketRelay.Channels.Teams/Altivy.PocketRelay.Channels.Teams.csproj src/Altivy.PocketRelay.Channels.Teams/
COPY src/Altivy.PocketRelay.Agents.AgentHost/Altivy.PocketRelay.Agents.AgentHost.csproj src/Altivy.PocketRelay.Agents.AgentHost/
COPY src/Altivy.PocketRelay.Agents.ClaudeCode/Altivy.PocketRelay.Agents.ClaudeCode.csproj src/Altivy.PocketRelay.Agents.ClaudeCode/
COPY src/Altivy.PocketRelay.Agents.Hooks/Altivy.PocketRelay.Agents.Hooks.csproj src/Altivy.PocketRelay.Agents.Hooks/
COPY src/Altivy.PocketRelay.Agents.Acp/Altivy.PocketRelay.Agents.Acp.csproj src/Altivy.PocketRelay.Agents.Acp/
COPY src/Altivy.PocketRelay.Persistence.Sqlite/Altivy.PocketRelay.Persistence.Sqlite.csproj src/Altivy.PocketRelay.Persistence.Sqlite/
COPY src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj src/Altivy.PocketRelay.Host/
RUN dotnet restore src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj
COPY src/ src/
RUN dotnet publish src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj \
    -c Release -o /app --no-restore /p:UseAppHost=false

FROM ${BASE_IMAGE} AS final
LABEL org.opencontainers.image.title="pocketrelay" \
      org.opencontainers.image.description="Altivy Pocket Relay: sessao remota de agentes de IA pelo app de mensagens" \
      org.opencontainers.image.source="https://github.com/altivy-it/PocketRelay" \
      org.opencontainers.image.vendor="Altivy"
# O CLI do Claude Code e montado do host (versao fixada pela instalacao do host); nao se atualiza aqui.
ENV DOTNET_EnableDiagnostics=0 \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DISABLE_AUTOUPDATER=1 \
    HOME=/var/lib/pocketrelay/home
WORKDIR /app
COPY --from=build /app ./
# Em execucao, sobrescreva com o UID dono dos secrets (chmod 600) e das pastas de projeto.
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/Altivy.PocketRelay.Host.dll"]
