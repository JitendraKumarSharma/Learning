# Build context: solution root
# "base" is the stage Visual Studio uses for F5 debugging (fast mode).
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY MicroserviceKafka.Model/MicroserviceKafka.Model.csproj MicroserviceKafka.Model/
COPY MicroserviceKafka.OrderService/MicroserviceKafka.OrderService.csproj MicroserviceKafka.OrderService/
RUN dotnet restore MicroserviceKafka.OrderService/MicroserviceKafka.OrderService.csproj
COPY MicroserviceKafka.Model/ MicroserviceKafka.Model/
COPY MicroserviceKafka.OrderService/ MicroserviceKafka.OrderService/
RUN dotnet publish MicroserviceKafka.OrderService/MicroserviceKafka.OrderService.csproj -c $BUILD_CONFIGURATION -o /app/publish --no-restore

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "MicroserviceKafka.OrderService.dll"]
