FROM postgres:18
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl libicu76 libssl3t64 tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -m 0700 -o 1654 -g 1654 /var/lib/cairn
COPY publish/ /opt/cairn/server/
WORKDIR /opt/cairn/server
ENV PATH="/opt/cairn/server:${PATH}"
USER 1654:1654
RUN test "$(command -v cairn-server)" = /opt/cairn/server/cairn-server
ENTRYPOINT ["/opt/cairn/server/cairn-server"]
CMD []
