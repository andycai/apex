#!/bin/bash
#
# 打本地 NuGet 包，并用这些包（而不是源码树）编译一个临时工程。
#
# 为什么需要第二步：`dotnet pack` 成功只说明「包造出来了」。业务仓真正要的是
# 「只引 nupkg 就能编译、并且源生成器还在产出 MsgIds/MsgMeta/ProtoRegistry」。
# 少了这一步，最容易漏的是分析器包的布局——它必须落在 analyzers/dotnet/cs
# 而不是 lib/，否则包装上了但编译报「没有 Generated 命名空间」。
#
# 用法：./scripts/pack.sh [版本号]
set -euo pipefail

cd "$(dirname "$0")/.."
ROOT="$PWD"
VERSION="${1:-}"

if [ -n "$VERSION" ]; then
  echo "== 用临时版本号 ${VERSION} 打包（不改 Directory.Build.props）=="
  VERSION_ARG="-p:ApexVersion=$VERSION"
  VERSION_STR="$VERSION"
else
  VERSION_STR="$(sed -n 's:.*<ApexVersion>\(.*\)</ApexVersion>.*:\1:p' Directory.Build.props | head -1)"
  VERSION_ARG=""
fi

OUT="$ROOT/artifacts/nuget"
rm -rf "$OUT"

echo "== 打包（版本 ${VERSION_STR}）=="
# 打包本身的失败必须让脚本失败：以前是 `| grep ... || true`，打包报错照样往下走。
PACK_LOG="$(mktemp -t apex-pack.XXXXXX)"
# shellcheck disable=SC2086
if ! dotnet pack Apex.sln -c Release -o "$OUT" --nologo $VERSION_ARG >"$PACK_LOG" 2>&1; then
  grep -E "error" "$PACK_LOG" | sort -u | head -20 >&2
  echo "== 打包失败（完整日志 $PACK_LOG）==" >&2
  exit 1
fi
grep -E "Successfully created" "$PACK_LOG" | sed 's/^ *//' || true

# 期望的包数 = src/ 下的工程数：写死一个数字，少打一个包也能过（以前是「至少 13」，实际有 14 个）。
expected=$(find src -mindepth 2 -maxdepth 2 -name '*.csproj' | wc -l | tr -d ' ')
count=$(find "$OUT" -name '*.nupkg' | wc -l | tr -d ' ')
echo "  $count 个包（src/ 下 $expected 个工程）"
if [ "$count" -ne "$expected" ]; then
  echo "== 包数量不对：src/ 下有 $expected 个工程，只打出 $count 个包 ==" >&2
  exit 1
fi

# 先取清单再查：`unzip -l | grep -q` 在 pipefail 下会因为 grep 提前退出、unzip 收到 SIGPIPE
# 而被判成失败——包是对的，检查却时好时坏地报「布局错了」。
analyzer_listing=$(unzip -l "$OUT/Apex.SourceGenerator.$VERSION_STR.nupkg")
if ! grep -q "analyzers/dotnet/cs/Apex.SourceGenerator.dll" <<<"$analyzer_listing"; then
  echo "== 分析器包布局错了：dll 不在 analyzers/dotnet/cs 下，业务仓引用后不会生成任何代码 ==" >&2
  exit 1
fi

echo "== 冒烟：用这些包编译一个临时工程 =="
TMP="$(mktemp -d -t apex-pack-smoke.XXXXXX)"
trap 'rm -rf "$TMP"' EXIT

cat > "$TMP/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$OUT" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

cat > "$TMP/PackSmoke.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Apex.Core" Version="$VERSION_STR" />
    <PackageReference Include="Apex.Hosting" Version="$VERSION_STR" />
    <PackageReference Include="Apex.Transport.Tcp" Version="$VERSION_STR" />
    <PackageReference Include="Apex.Protobuf" Version="$VERSION_STR" />
    <PackageReference Include="Apex.SourceGenerator" Version="$VERSION_STR" />
    <PackageReference Include="NextBattle.Core" Version="$VERSION_STR" />
    <PackageReference Include="Google.Protobuf" Version="3.30.2" />
    <PackageReference Include="Grpc.Tools" Version="2.66.0" PrivateAssets="All" />
  </ItemGroup>
  <ItemGroup>
    <Protobuf Include="$ROOT/proto/messages.proto" ProtoRoot="$ROOT/proto" GrpcServices="None" />
    <AdditionalFiles Include="$ROOT/proto/messages.proto" Link="Contract/messages.proto" />
    <AdditionalFiles Include="$ROOT/proto/msg_id.json" Link="Contract/msg_id.json" />
    <AdditionalFiles Include="$ROOT/proto/topology.json" Link="Contract/topology.json" />
  </ItemGroup>
</Project>
EOF

cat > "$TMP/Program.cs" <<'EOF'
using Apex.Protocol;
using NextBattle;

// 冒烟只证三件事：框架类型能引到、源生成器还在产出代码、战斗内核能出结果。
Console.WriteLine($"  AddCoinsReq 号 = {Apex.Demo.MsgIds.AddCoinsReq}（生成器产物）");
Console.WriteLine($"  本服 = {Apex.Demo.Topology.LocalZone}/{Apex.Demo.Topology.LocalNode}（拓扑生成物）");
Console.WriteLine($"  帧头 = {FrameCodec.HeaderSize} 字节");
var outcome = BattleEngine.Run(new BattleSetup(1, 42UL, new[]
{
    new BattleUnitDef(1, 0, Fix.FromInt(100), Fix.FromInt(20), Fix.FromInt(5), Fix.FromInt(30)),
    new BattleUnitDef(2, 1, Fix.FromInt(90), Fix.FromInt(18), Fix.FromInt(4), Fix.FromInt(20)),
}));
Console.WriteLine($"  战斗摘要 = {outcome.Hash64:x16}");
if (Apex.Demo.MsgIds.AddCoinsReq == 0 || outcome.WinnerSide < 0)
{
    Console.Error.WriteLine("  冒烟失败：生成器或战斗内核没生效");
    return 1;
}
return 0;
EOF

( cd "$TMP" && dotnet run --nologo 2>&1 | tail -6 )

echo "== 打包与消费冒烟通过 =="
echo "   业务仓改法：nuget.config 指向 ${OUT}，把 ProjectReference 换成 PackageReference 并钉住 ${VERSION_STR}"
