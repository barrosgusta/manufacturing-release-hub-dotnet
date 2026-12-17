FROM postgres:18.7-trixie@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 AS postgres
COPY --chmod=0444 containers/init.sql /docker-entrypoint-initdb.d/

FROM mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/ReleaseHub.Core/*.csproj src/ReleaseHub.Core/
COPY src/ReleaseHub.ServiceDefaults/*.csproj src/ReleaseHub.ServiceDefaults/
COPY src/ReleaseHub.Web/*.csproj src/ReleaseHub.Web/
COPY src/ReleaseHub.Worker/*.csproj src/ReleaseHub.Worker/
COPY src/ReleaseHub.MockErp/*.csproj src/ReleaseHub.MockErp/
# Razor files arrive after this cache layer. Request the Blazor assets explicitly.
RUN dotnet restore src/ReleaseHub.Web -p:RequiresAspNetWebAssets=true && \
    dotnet restore src/ReleaseHub.Worker && \
    dotnet restore src/ReleaseHub.MockErp
COPY src/ src/

FROM build AS web-build
RUN dotnet publish src/ReleaseHub.Web -c Release --no-restore -o /out -p:UseAppHost=false && \
    test -s /out/wwwroot/_framework/blazor.web.js

FROM build AS worker-build
RUN dotnet publish src/ReleaseHub.Worker -c Release --no-restore -o /out -p:UseAppHost=false

FROM build AS erp-build
RUN dotnet publish src/ReleaseHub.MockErp -c Release --no-restore -o /out -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60 AS runtime
WORKDIR /app
COPY --chmod=0444 containers/health.sh /health.sh
USER $APP_UID
HEALTHCHECK --interval=5s --timeout=3s --start-period=15s --retries=5 CMD ["bash", "/health.sh"]

FROM runtime AS mock-erp
COPY --from=erp-build /out/ .
ENTRYPOINT ["dotnet", "ReleaseHub.MockErp.dll"]

FROM runtime AS worker
ENV ASPNETCORE_HTTP_PORTS="" RELEASE_HUB_HEALTH_PORT=8080
COPY --from=worker-build /out/ .
ENTRYPOINT ["dotnet", "ReleaseHub.Worker.dll"]

FROM runtime AS portal
COPY --from=web-build /out/ .
ENTRYPOINT ["dotnet", "ReleaseHub.Web.dll"]
