# Seven or Bust! official server image.
# Build:  docker build -t seven-or-bust .
# Run:    docker run -p 8787:8787 -e PUBLIC_BASE_URL=https://your.domain seven-or-bust
# Put a TLS reverse proxy in front for wss:// clients (the game is served from the same origin).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY server/Server.csproj server/
RUN dotnet publish server/Server.csproj -c Release -o /app --no-self-contained
COPY index.html manifest.webmanifest sw.js /app/wwwroot/
COPY icons /app/wwwroot/icons

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    PORT=8787
EXPOSE 8787
ENTRYPOINT ["dotnet", "flip7-server.dll"]
