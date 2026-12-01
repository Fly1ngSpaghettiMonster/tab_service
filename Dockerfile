FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/TabService/TabService.csproj src/TabService/
RUN dotnet restore src/TabService/TabService.csproj
COPY src/ src/
# Declared here so that a new version does not invalidate the restore layer.
ARG APP_VERSION=dev
ARG NET_VERSION=0.0.0
ARG GIT_SHA=unknown
RUN dotnet publish src/TabService/TabService.csproj -c Release -o /app --no-restore \
    -p:Version=$NET_VERSION \
    -p:InformationalVersion=$APP_VERSION+$GIT_SHA \
    -p:IncludeSourceRevisionInInformationalVersion=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ARG APP_VERSION=dev
ARG GIT_SHA=unknown
LABEL org.opencontainers.image.version=$APP_VERSION \
      org.opencontainers.image.revision=$GIT_SHA
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TabService.dll"]
