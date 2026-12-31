FROM golang:1.27.5-alpine AS build
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY *.go origin.txt schema.sql signin.html ./
COPY internal/ ./internal/
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/marketplace .

FROM scratch
WORKDIR /app
COPY --from=build /out/marketplace /app/marketplace
COPY --from=build /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt
ENV MARKETPLACE_ADDR=:8080 MARKETPLACE_CA=/run/secrets/marketplace
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["/app/marketplace"]
