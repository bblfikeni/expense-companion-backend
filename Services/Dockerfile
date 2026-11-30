FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG SERVICE
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY Companion.Configuration/ Companion.Configuration/
COPY Companion.Core/ Companion.Core/
COPY Companion.Data/ Companion.Data/
COPY Companion.Events/ Companion.Events/
COPY Companion.Messaging/ Companion.Messaging/
COPY Services/${SERVICE}/ Services/${SERVICE}/
RUN dotnet publish "Services/${SERVICE}/${SERVICE}.csproj" -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet"]
