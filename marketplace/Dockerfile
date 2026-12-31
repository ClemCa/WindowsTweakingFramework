FROM golang:1.26-alpine AS build
WORKDIR /src
COPY go.mod main.go ./
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/marketplace .

FROM scratch
WORKDIR /app
COPY --from=build /out/marketplace /app/marketplace
ENV MARKETPLACE_ADDR=:8080
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["/app/marketplace"]
