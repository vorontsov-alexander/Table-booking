FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG SERVICE
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Contracts/Contracts.csproj src/Contracts/
COPY src/Booking.Api/Booking.Api.csproj src/Booking.Api/
COPY src/Notifications.Api/Notifications.Api.csproj src/Notifications.Api/
RUN dotnet restore "src/${SERVICE}/${SERVICE}.csproj"
COPY src/ src/
RUN dotnet publish "src/${SERVICE}/${SERVICE}.csproj" --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
