# Luban 运行时（服务端副本）

来源：Unity 包 `com.code-philosophy.luban` **v1.2.0** 的 `Runtime/` 目录，只拷了三份：

| 文件 | 为什么需要 |
| --- | --- |
| `ByteBuf.cs` | 生成代码解析 `.bytes` 全靠它；读表逻辑里 `ReadInt/ReadString/ReadSize` 都是它的方法 |
| `BeanBase.cs` | 每个生成 bean 的基类（`Tables`/`Tb*` 都间接继承它） |
| `StringUtil.cs` | 生成 bean 的 `ToString` 用到 |

没拷 `SimpleJSON/`：那部分只在「运行时直接读 json 表」时用得上，本工程只读二进制表；
其中的 `SimpleJSONUnity.cs` 还依赖 `UnityEngine`，放进来会让服务端无法编译到 `net8.0`。

本地只加了两行 `#nullable disable`（上游按 Unity 编译、不开可空分析），其余是上游原样代码。

## 为什么是副本而不是引用

硬规则：服务端与 Unity 工程没有编译期依赖，两端只共享「协议源」与「配置源」。
Unity 包在构建机本地缓存（`next/UnityProject/Library/PackageCache/`，不入库、不同机器路径不同），
服务端不能引用它。

代价是版本必须手工对齐：**升级 Luban 时，`next/UnityProject/Packages/manifest.json` 的包版本、
`next/tools/luban/` 的 CLI 版本、这里的三个文件必须一起换**。三者不一致的典型症状是编译通过、
运行时解析某张表崩在 `ByteBuf` 里 —— 因为生成代码调用了旧运行时没有的方法。

## 改动记录

- 2026-11-24 首次拷入，随「配置表：服务端 target + 加载器」引入。
