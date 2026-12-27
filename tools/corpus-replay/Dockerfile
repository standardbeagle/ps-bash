# The throwaway machine of layer 3. Built with a network, run without one (live.py).
# Ubuntu 24.04 has bash 5.2.21, the version of the repository's oracle recordings.
FROM ubuntu:24.04
RUN apt-get update && apt-get install -y --no-install-recommends \
    bash coreutils diffutils file findutils gawk binutils git grep jq ripgrep sed tree xxd bsdextrautils python3 \
    libicu74 libssl3 ca-certificates libstdc++6 && rm -rf /var/lib/apt/lists/*
COPY bin /opt/ps-bash
COPY inside.py /opt/inside.py
RUN mkdir /repo && git config --system --add safe.directory /repo && useradd -M -d /nonexistent runner && ln -s /opt/ps-bash/ps-bash /usr/local/bin/ps-bash
USER runner
WORKDIR /repo
ENTRYPOINT ["python3", "-I", "/opt/inside.py"]
