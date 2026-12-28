FROM golang:1.26-alpine AS build
WORKDIR /src
COPY go.mod main.go upload.go ./
COPY internal/ ./internal/
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/update-server . \
    && mkdir /out/releases

FROM scratch
WORKDIR /app
COPY --from=build /out/update-server /app/update-server
COPY --from=build --chown=10001:10001 /out/releases /data/releases
ENV UPDATE_ADDR=:8080 UPDATE_ROOT=/data/releases
VOLUME ["/data/releases"]
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["/app/update-server"]
