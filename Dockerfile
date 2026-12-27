FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.Build.props .
COPY src/SeatLock/SeatLock.csproj src/SeatLock/packages.lock.json src/SeatLock/
RUN dotnet restore src/SeatLock/SeatLock.csproj --locked-mode
COPY src/SeatLock/ src/SeatLock/
RUN dotnet publish src/SeatLock/SeatLock.csproj -c Release --no-restore -o /publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /publish/ .
RUN mkdir /data && chown app:app /data
ENV ASPNETCORE_HTTP_PORTS=8080 SeatLock__Database=/data/seatlock.db
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "SeatLock.dll"]
