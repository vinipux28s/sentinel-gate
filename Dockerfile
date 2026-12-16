FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /work
COPY Directory.Build.props global.json ./
COPY src/Limiter.Core/Limiter.Core.csproj src/Limiter.Core/
COPY src/Limiter.Proxy/Limiter.Proxy.csproj src/Limiter.Proxy/
COPY src/Limiter.Demo/Limiter.Demo.csproj src/Limiter.Demo/
# Persistent compiler and MSBuild workers can keep a rootless BuildKit step's cgroup busy.
RUN dotnet restore src/Limiter.Demo/Limiter.Demo.csproj --disable-build-servers
COPY src/ src/

FROM build AS publish-demo
RUN dotnet publish src/Limiter.Demo -c Release --no-restore --disable-build-servers -p:UseAppHost=false -o /out

FROM build AS publish-proxy
RUN dotnet publish src/Limiter.Proxy -c Release --no-restore --disable-build-servers -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID

FROM runtime AS demo
COPY --from=publish-demo /out/ .
HEALTHCHECK --interval=20s --timeout=5s --start-period=5s --retries=3 \
    CMD ["dotnet", "Limiter.Demo.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Limiter.Demo.dll"]

FROM runtime AS proxy
COPY --from=publish-proxy /out/ .
HEALTHCHECK --interval=20s --timeout=5s --start-period=5s --retries=3 \
    CMD ["dotnet", "Limiter.Proxy.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Limiter.Proxy.dll"]
