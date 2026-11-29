FROM mcr.microsoft.com/dotnet/aspnet:8.0.30
WORKDIR /app
COPY my-clients-ca.crt /usr/local/share/ca-certificates/zeka-my-clients.crt
RUN update-ca-certificates
COPY app/ ./
USER app
