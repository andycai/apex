# 生产镜像：Native AOT 单文件 + 无 shell 的运行时基底 + 非 root。
#
# 为什么 AOT 而不是自包含 JIT：
#   ① 仓库的架构约束是「启动期零反射」，而反射式 JSON 在 AOT 下才真的会炸——
#      只跑 JIT 的话这类缺陷没有信号（见 scripts/aot.sh 的注释）；
#   ② 冷启动从几百毫秒降到几十毫秒，滚动发布时探针通过得更快。
#
# 为什么构建阶段要装 clang：
#   Native AOT 在 Linux 上要 clang 与 zlib 头文件。这不是「顺手装的依赖」，
#   缺了它就报 linker 错，而错误发生在 publish 的最后一步（前面全部编译通过）。
#
# 为什么运行时基底用 runtime-deps 而不是 aspnet/runtime：
#   我们的产物是自包含原生二进制，运行时镜像里只需要 glibc（以及 openssl）。
#   镜像越小，每台机器上多放一个副本的成本越低。

# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
# binutils 必须显式装：ILC 用 `-fuse-ld=bfd` 调 ld.bfd，而它只是 clang 的 Recommends，
# 在 --no-install-recommends 下不会被带上 —— 症状是编译全部通过、最后一步链接报
# `clang : error : linker command failed`（真正的 ld 错误被 MSB3073 吞掉）。
RUN apt-get update \
 && apt-get install -y --no-install-recommends clang binutils zlib1g-dev \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src

# 先只拷工程文件，让 restore 的层能被缓存：改一行代码不该重跑 restore。
COPY Directory.Build.props Apex.sln ./
COPY src/ src/
COPY samples/ samples/
COPY tests/ tests/
COPY proto/ proto/
COPY generated/ generated/
COPY tools/ tools/

# RID 必须跟着构建平台走：写死 linux-x64 在 arm64 构建机（Apple Silicon 默认）上会链接失败，
# 报的是 `/usr/bin/ld.bfd: unrecognised emulation mode: elf_x86_64` ——
# 因为 ld.bfd 是 arm64 的，它只认 aarch64 的模拟模式，而错误发生在 publish 最后一步。
# TARGETARCH 由 BuildKit 在跨架构构建时注入；普通 `docker build` 不给它，
# 那就退回构建机自己的 uname（Apple Silicon 上是 aarch64 —— 给它 amd64 会又撞上同一个链接错）。
ARG TARGETARCH=

# -p:ApexPublishAot=true 是「由工程自己打开 PublishAot」，不是全局 -p:PublishAot=true：
# 全局属性会流进 restore 的多 TFM 枚举，把 netstandard2.1 的那一份也要求 AOT。
RUN ARCH="${TARGETARCH:-$(uname -m)}" \
 && RID="$(case "${ARCH}" in arm64|aarch64) echo arm64 ;; *) echo x64 ;; esac)" \
 && dotnet publish samples/Server.Host -c Release -r "linux-${RID}" \
      -p:ApexPublishAot=true -o /out -v q --nologo

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble

# 非 root 是硬要求：一个跑游戏逻辑的进程被拿下时，能读 /etc/shadow 与否是两回事。
RUN groupadd --system --gid 10001 apex \
 && useradd --system --uid 10001 --gid apex --no-create-home --shell /usr/sbin/nologin apex

WORKDIR /app
COPY --from=build /out/Server.Host /app/Server.Host
RUN chown -R apex:apex /app

USER apex

# 探针端口由宿主读环境变量决定（框架不该知道有没有 HTTP 端口）。
ENV HEALTHZ_PORT=8080 \
    DRAIN_GRACE_MS=5000

# 7101 = 游戏端口，8080 = 探针端口。EXPOSE 只是文档，真正的映射在编排层。
EXPOSE 7101 8080

# 没有 HEALTHCHECK：runtime-deps 里没有 curl/wget，
# 用 shell 写探针会让镜像重新带上一个 shell，与「编排层用 httpGet 探针」重复且更差。
# k8s 用 readinessProbe/livenessProbe，docker run 用 --health-cmd 自行带工具。

ENTRYPOINT ["/app/Server.Host"]
CMD ["--port", "7101"]
