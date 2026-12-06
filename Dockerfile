FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY InventoryAPI.csproj ./
RUN dotnet restore InventoryAPI.csproj

COPY . ./
RUN dotnet publish InventoryAPI.csproj \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# Required by the Linux GSSAPI/Kerberos native runtime dependency.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080
COPY --from=build /app/publish ./
USER $APP_UID

ENTRYPOINT ["dotnet", "InventoryAPI.dll"]
