FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Api.Baas/Api.Baas.csproj", "Api.Baas/"]
COPY ["Contracts/Contracts.csproj", "Contracts/"]
COPY ["DataReader.Elastic/DataReader.Elastic.csproj", "DataReader.Elastic/"]
COPY ["Services/Services.csproj", "Services/"]
COPY ["nuget.config", "."]
RUN dotnet restore "./Api.Baas/Api.Baas.csproj"
COPY . .
WORKDIR "/src/Api.Baas"
RUN dotnet build "./Api.Baas.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Api.Baas.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# The canonical command-schema catalogue lives in the Api project (this csproj excludes Schemas\**).
# Copy it to /app/Schemas so the default Schema:PathRoot ("Schemas") resolves in the container.
COPY --from=build /src/Api/Schemas ./Schemas
ENTRYPOINT ["dotnet", "Api.Baas.dll"]
