# DevRpc CC server as a container (alternative to App Service: Container Apps, a VM, on-prem).
# Build from the repository root:
#   docker build -f deploy/docker/Dockerfile -t devrpc-server .
#   docker run -p 8080:8080 -e DevRpc__ApiKey=<64-char key> devrpc-server
# Put it behind TLS (reverse proxy / ingress); keys travel in headers.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/DevRpc.Protocol/ src/DevRpc.Protocol/
COPY src/DevRpc.Server/ src/DevRpc.Server/
RUN dotnet publish src/DevRpc.Server/DevRpc.Server.csproj -c Release -o /app --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
# Health probe for your orchestrator: GET /health (anonymous).
ENTRYPOINT ["dotnet", "DevRpc.Server.dll"]
