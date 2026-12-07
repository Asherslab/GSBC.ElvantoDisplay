# Build natively for the target arch; the final stage only copies the published app. The server publishes the web UI
# (Web, Blazor WebAssembly) with it, into wwwroot, with fingerprinted file names.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY Contracts/GSBC.ElvantoDisplay.Contracts.csproj Contracts/
COPY Web/GSBC.ElvantoDisplay.Web.csproj Web/
COPY Server/GSBC.ElvantoDisplay.Server.csproj Server/
RUN dotnet restore Server -a $TARGETARCH
COPY Contracts/ Contracts/
COPY Web/ Web/
COPY Server/ Server/
RUN dotnet publish Server -a $TARGETARCH -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "GSBC.ElvantoDisplay.Server.dll"]
