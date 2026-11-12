FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Api/Api.csproj", "Api/"]
COPY ["Contracts/Contracts.csproj", "Contracts/"]
COPY ["Services/Services.csproj", "Services/"]
COPY ["Bus.RabbitMq/Bus.RabbitMq.csproj", "Bus.RabbitMq/"]
COPY ["DataReader.Elastic/DataReader.Elastic.csproj", "DataReader.Elastic/"]
COPY ["Payments.Stripe/Payments.Stripe.csproj", "Payments.Stripe/"]
COPY ["Analytics.Google/Analytics.Google.csproj", "Analytics.Google/"]
COPY ["nuget.config", "."]
RUN dotnet restore "./Api/Api.csproj"
COPY . .
WORKDIR "/src/Api"
RUN dotnet build "./Api.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Api.dll"]
