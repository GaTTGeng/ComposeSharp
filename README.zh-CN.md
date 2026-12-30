# ComposeSharp

[![CI](https://github.com/GaTTGeng/ComposeSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/GaTTGeng/ComposeSharp/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/ComposeSharp.Engine.svg)](https://www.nuget.org/packages/ComposeSharp.Engine)
[![License](https://img.shields.io/github/license/GaTTGeng/ComposeSharp.svg)](LICENSE)

[English](README.md)

ComposeSharp 不是把 `docker compose` 包一层进程调用。它试图解决另一个问题：当你的 .NET 程序需要把一组容器当作“自己管理的项目”时，怎样直接读取 Compose 文件、调用 Docker Engine，并能稳定地找回、观察和清理这组资源。

它会给容器、网络和卷加上 Compose 项目标签。也就是说，`orders-dev` 和 `orders-test` 即使共用一个 Docker daemon，`PsAsync`、`DownAsync`、`ScaleAsync` 看到和处理的仍是各自的资源范围。

## 适合什么场景

- 开发工具在本地拉起一套依赖服务。
- 集成测试根据 Compose 文件准备和回收环境。
- 内部控制面或桌面程序直接管理 Docker 项目。
- 需要读取 Compose YAML，但不希望把 YAML 字典散落在业务代码中。

如果你的首要目标是与 Docker Compose CLI 完全一致，尤其依赖 BuildKit、`watch` 同步、复杂多文件合并或所有 Compose Specification 细节，请暂时直接使用 Docker Compose CLI。ComposeSharp 把目前尚未完成的部分明确写在下文和 [路线图](docs/roadmap.md) 中。

## 从文件到 Docker 资源

```text
compose.yml / .env / env_file
              ↓
      ComposeSharp.Loader
      强类型服务、端口、卷、网络与部署提示
              ↓
      ComposeSharp.Engine
      Docker 容器、网络、卷与项目标签
```

**端口发布。** 与 3.0.0 一样，`ports: ["80"]` 仅声明容器端口，不要求 Docker 将其发布到宿主机。`{target: 80}` 也一样，即使另填了 `host_ip`，只要省略 `published` 就不会创建主机绑定。这是 ComposeSharp 的默认行为，其他 Compose 实现可能不同。

需要动态分配主机端口时，请显式写成 `"127.0.0.1:0:80"` 或 `{target: 80, published: "0", host_ip: "127.0.0.1"}`。需要固定主机端口时可写成 `"127.0.0.1:8080:80"`。发布时若省略主机 IP，Docker 将使用网络默认绑定地址，可能监听所有网络接口。`PortAsync` 返回所选运行中容器和协议的第一个绑定；端口未发布时抛出 `InvalidOperationException`。

短格式和长格式端口映射会保留显式 IPv4、IPv6 主机地址、TCP/UDP/SCTP 协议和多个主机绑定。目标端口范围会展开为独立端口；单个目标端口的发布范围交由 Docker 从中分配端口。加载时会拒绝无效范围、同一服务内冲突的固定主机端口、同时使用 host 网络模式和端口，以及不支持的长格式选项。Windows Docker NAT 不支持单个目标端口的发布范围；连接 Windows daemon 时会在创建资源之前拒绝该配置。端口名称会保留在配置快照中；不支持 Swarm `mode`、`app_protocol` 等其他长格式选项。

Loader 会寻找 `docker-compose.yml`、`compose.yml`、`compose.yaml` 或 `docker-compose.yaml`，读取 `.env` 和服务的 `env_file`，再展开 YAML 中的变量。解析结果包含镜像、build、命令、环境、端口、卷、网络、健康检查、重启策略、profiles、labels、logging、capabilities、资源限制以及部分 `deploy` 字段。

### 变量插值

展开 YAML 时，ComposeSharp 优先使用进程环境变量，其次使用项目的 `.env`。服务的 `env_file` 只会写入该容器的环境，不作为插值来源。未设置的变量会展开为空；可使用 `-`/`:-` 指定默认值，或使用 `?`/`:?` 强制要求变量存在。`$$` 会生成字面量 `$`；必需变量缺失时，错误会同时指出变量名和 Compose 文件。

`ComposeFileMerger.MergeWithEnv` 会在本次合并中优先使用显式 override，其次才是进程环境和 `.env`。它不会修改进程级环境变量，因此并发合并互相隔离，调用方也无需恢复环境状态。

多文件加载按规范化后的主机 IP、发布端口、目标端口和协议匹配端口绑定。同一绑定以最后一条声明为准，位置取第一次出现的位置，基础文件或后续文件首次引入的列表也遵循此规则。单文件加载仍保留每条声明。具体规则和限制见[合并语义](docs/merge-semantics.md)。

### 服务挂载

合并多个文件时，服务的 `volumes` 按容器内的目标路径匹配。同一目标以最后一条受支持的挂载声明完整替换前一条，保留首次出现的位置。基础文件内部或后续文件首次引入的列表也遵循此规则。单文件加载仍拒绝重复的挂载目标。

通过 `ServiceDefinition.Mounts` 读取 `volumes` 的长短格式条目；`ServiceDefinition.Volumes` 仅保留原始短格式字符串。绑定挂载的源路径必须在 Docker 守护进程所在主机上存在。即使挂载来自后置文件，相对路径也以首个 Compose 文件所在目录为基准。Windows 盘符会保留。示例：

```yaml
services:
  app:
    image: alpine
    volumes:
      - ./config:/config:ro
      - shared:/shared:ro
      - { type: volume, source: data, target: /data, volume: { nocopy: true } }
      - /anonymous
      - { type: tmpfs, target: /scratch, tmpfs: { size: 1048576 } }
volumes:
  shared: { external: true, name: existing-data }
  data:
    driver: local
```

`ComposeProject.VolumeDefinitions` 保留卷驱动、映射格式的 `driver_opts` 和标签。项目管理的卷（包括隐式声明的卷）使用项目前缀和归属标签。完整执行 `DownAsync` 时默认保留命名卷，设置 `RemoveVolumes = true` 后才移除。要删除仍挂载的匿名卷，请在关闭项目之前调用 `RemoveAsync` 并设置 `Volumes = true`。项目管理卷的自定义名称、不支持的选项和无效路径在两种模式下都会触发 `ComposeValidationException`。支持范围见[字段矩阵](docs/compose-field-matrix.md)。

使用 `external: true` 时，卷的所有者须提前提供已有的 Docker 卷。ComposeSharp 原样使用 `name`（省略时使用声明键），不加项目前缀。仅外部卷支持 `name`，且不能配置驱动、驱动选项或标签。创建基础设施前会检查选中服务引用的外部卷，每次创建容器前还会复查。请在启动和使用期间保持卷存在：Docker 无法原子地完成检查与挂载；若所有者在两次调用之间移除卷，Docker 可能创建同名替代卷。

ComposeSharp 不会向 Docker 发送针对外部卷的创建或移除请求。关闭项目时请保留 Compose 文件，即使设置 `RemoveVolumes = true`，声明为外部卷的资源也会保留。缺少文件时只能依据项目标签判断归属。请勿将使用方的项目标签赋予外部卷，也不要与项目管理卷重名。外部卷并不自动只读，请按需设置 `read_only` 和 `volume.nocopy`。

### Loader 诊断

输入无效时会抛出 `ComposeValidationException`。异常消息及其结构化属性会给出解析后的来源文件和稳定的 YAML 属性路径；服务级错误还会给出服务名。YAML 解析错误在可用时包含从 1 开始的行号、列号，并通过 `InnerException` 保留原始异常。例如：`Invalid Compose input in 'C:\app\compose.yaml' at 'services.api.environment', service 'api': expected a YAML list or mapping, but found scalar 'invalid'.` 使用 `LoadMerged` 时，由覆盖文件引入的无效节点会指向相应的覆盖文件。

## 快速体验

```powershell
dotnet add package ComposeSharp.Engine
```

```csharp
using ComposeSharp.Api;
using ComposeSharp.Engine;

var compose = new ComposeService();
var project = new ComposeProjectContext
{
    ProjectName = "orders-dev",
    WorkingDirectory = @"C:\src\orders"
};

var config = compose.LoadProject(project);
Console.WriteLine(string.Join(", ", config.Services));

await compose.UpAsync(project, new ComposeUpOptions
{
    Pull = "always",
    Scale = new Dictionary<string, int> { ["api"] = 2 }
});

foreach (var container in await compose.PsAsync(project))
    Console.WriteLine($"{container.Service}: {container.State}");
```

在 ASP.NET Core 或其他使用 Microsoft DI 的程序中，可安装 `ComposeSharp.DependencyInjection` 并调用：

```csharp
builder.Services.AddComposeSharp();
```

`ComposeProjectContext` 不会被隐藏到全局配置里。项目名、工作目录、镜像仓库凭据和 Docker socket 都由调用方明确传入，这对同一进程管理多个项目很重要。

## 用已有快照预览关闭范围

使用具体类 `ComposeService`，传入已采集的 `ContainerSummary` 和 `VolumesSummary` 列表。`PreviewDown` 只读取本地配置，不访问 Docker，也不要求现有 `IComposeService` 实现新增方法。

```csharp
var preview = compose.PreviewDown(project, containerSnapshot, volumeSnapshot,
    new ComposeDownOptions { RemoveVolumes = true });
foreach (var volume in preview.Volumes)
    Console.WriteLine(volume.Disposition);
```

示例中的参数只用于预览。`Candidate` 表示快照符合当前配置的服务选择和归属规则。显式指定服务列表时，即使列出全部服务，项目卷也会保留。配置中声明的外部卷始终保留。`Unknown` **不保证保留**：实际执行 `DownAsync` 时，仅按标签筛选的资源或带有旧项目标签的卷仍可能受到影响。预览不能发现快照遗漏的资源，也不判断匿名卷的归属、不覆盖网络或报告实际执行结果。详见[预览边界](docs/compose-field-matrix.md#offline-teardown-preview)。

## 当前能力与边界

`restart: on-failure:N` 会将重试次数传给 Docker。次数范围为 0 到 2147483647；零或省略次数表示无限重试。非法后缀会被拒绝，错误包含源文件、服务和属性信息。

| 能力 | 当前实现 |
| --- | --- |
| 项目生命周期 | 创建项目网络，创建/启动/删除带标签的容器，列举项目容器，按需删除网络和卷，并通过 Docker Engine 构建已选择的服务。 |
| 服务控制 | start、stop、restart、pause、unpause、kill、remove、run、exec、attach、pull、push、scale、wait 和端口查询。 |
| 观察 | 容器、镜像、卷、日志、项目列表及其容器聚合状态（Docker 默认容器列表中不包含的项目需设置 `All`）、`TopAsync` 进程清单，以及 `VizAsync` 输出的 DOT 依赖图。 |
| 事件与文件变化 | `EventsAsync` 订阅按项目标签过滤的 Docker 事件流；`WatchAsync` 默认只向显式指定 build context 的服务报告首次变化，所有服务都收到通知后结束。共享 context 的每个服务都会收到通知。它不会启动服务、重建或同步文件。 |

请特别留意以下事实：

- `BuildAsync` 会将本地 build context 打包为 tar 并发送给 Docker Engine API。它会应用 `.dockerignore` 或所选 Dockerfile 对应的 `.dockerignore`、保留符号链接与 Unix 文件权限；被忽略的目录树只有在否定规则可能重新包含其后代时才会遍历；它会安全暂存位于上下文外的 Dockerfile，并在创建归档时响应取消。归档会写入临时文件而非进程内存。未赋值的 build argument 会在进程环境存在该变量时继承其值。它支持 Dockerfile、tags、target、build args、labels、`cache_from`、network mode、extra hosts、共享内存与内存限制、单个平台、pull 和 no-cache；`ComposeBuildOptions.LogConsumer` 会接收 Docker 构建状态，构建流中的错误会使操作失败。BuildKit 专用的 `cache_to`、多平台、`privileged`、`builder` 与 progress mode 选择尚未应用。
- `LogsAsync` 的回调区分标准输出和标准错误，并保留各流内的行顺序；未提供消费者时，控制台快照先显示标准输出，再显示标准错误。两种模式均可通过 `Follow = true` 实时接收日志行；取消调用即可停止跟随。
- `CopyAsync` 使用 Docker archive API，`ExportAsync` 通过 Docker Engine 流式导出服务容器文件系统 tar；两者都可以针对运行中、已停止或已创建的服务容器。复制时，容器侧路径使用 `service:/绝对路径`，本地侧使用文件系统路径；容器路径按目录处理。本地文件上传会写入所有匹配的服务容器；`ComposeCopyOptions.Index` 可指定一个副本，下载时默认只选择一个副本。`ComposeCopyOptions.All` 会包含通过 `RunAsync` 创建的一次性容器，`CopyResult.BytesCopied` 表示所有上传目标的文件内容字节总数。本地符号链接和下载归档中的符号链接会被拒绝；下载时保留 Unix 文件权限，并将硬链接展开为普通文件。
- `ExportAsync` 的文件输出（类似 `docker compose export -o`）仅支持 Windows 和 Linux。Linux 需要内核和 libc 提供 `statx`；不支持 macOS。请使用可信的本地目录，并确保文件系统支持原子重命名和仅所有者可访问的权限。目标必须不存在或为普通文件，不允许符号链接、重解析点或特殊文件。完整归档先写入同目录的受限临时文件，再一次性替换目标路径；不会回退为复制或原地截断。Linux 输出权限为 `0600`，Windows 使用仅允许所有者访问且不继承的 DACL。旧文件的权限、所有者和硬链接关系不会复制；指向旧文件的其他硬链接仍指向旧内容。
- 在执行替换前失败或检测到取消时，保留旧输出并尝试清理临时文件。替换成功后不再检查取消。并发导出到同一个普通文件路径时，以最后一次成功替换为准，不提供锁或比较交换。请勿在可由其他人修改目录项或文件类型的目录中使用。替换请求失败后，若结果无法确定（例如网络文件系统），将抛出 `ComposeExportCommitOutcomeUnknownException`；请检查输出后再重试。不会尝试回滚，可能留下受限临时文件。不保证断电后的持久性。
- `CommitAsync` 使用 Docker Engine commit 接口，并返回记录到新镜像上的镜像引用。它会应用 author、message、Dockerfile 风格的 `Changes`、`Pause`，并支持用 `ComposeCommitOptions.Index` 选择副本。
- `TopAsync` 使用 Docker Engine 进程列表 API，为每个运行中的服务容器返回一份进程清单；非运行中的容器会被省略。
- `WaitAsync` 会返回每个等待容器的退出码。汇总字段 `Code` 按容器 ID 的 ordinal 顺序选择第一个非零退出码，不受各 wait 的完成顺序影响。
- `GenerateAsync` 默认与 `LoadProject` 一样只返回项目摘要。显式设置 `ComposeGenerateOptions.IncludeRenderedYaml = true` 后，结果中的 `ComposeProjectConfig.RenderedYaml` 才会包含 YAML 快照。`Services` 按服务名选择服务（可包含未激活 profile 的服务）；空列表不选择任何服务，未知名称会报错。`ProjectName` 只改变输出名称。与 3.0.0 一样，摘要模式会忽略旧版 `Containers` 选项。渲染 YAML 时不会查询 Docker 容器，因此会拒绝非空的容器列表。
- 生成的 YAML 包含已解析的服务环境变量，`env_file` 的值会合并到 `environment`，因此可能包含秘密值。卷驱动选项也可能包含敏感信息。记录或分享渲染结果前，请检查整个返回对象。绑定挂载路径已转换为绝对路径，其他相对路径仍以源 Compose 文件目录为基准。未建模字段以及名称之外的网络、配置和密钥定义无法恢复。加载器特有的 deploy 结构会被保留，因此这是模型快照，不等同于完整的 Compose CLI 配置输出。该操作不会写入文件。详细语义见[生成与监听契约](docs/generate-watch.md)。
- `WatchAsync` 并发监听符合条件的 context。默认每个服务只收到一次 `rebuild` 通知，路径为 context 目录的绝对路径。枚举会等待每个监听目录发生变化，如果某些目录可能一直不变，请传入取消令牌。设置 `ComposeWatchOptions.Continuous = true` 后，也会监听隐式 build context，并持续报告创建、写入、删除和重命名条目的绝对路径，直到取消或释放枚举器。此模式下系统通知可能重复。不同 context 的到达顺序由文件系统决定，共享 context 的服务通知按服务名的 ordinal 顺序发出。没有符合条件的服务时，两种模式都会立即结束。未知服务、缺失 context、监听失败和缓冲区溢出会报错。取消会抛出取消异常，不会产生虚假的变化事件。`NoUp` 和 `Quiet` 作为兼容选项不执行操作；`Prune = true` 会抛出异常。监听不会解释 `develop.watch` 或 `.dockerignore`。
- `PublishAsync` 会把每个被选中服务的镜像打成 `repository:serviceName`，并使用 `ComposeProjectContext.RegistryAuth` 推送；返回值为每个服务一条 `PublishResult`，分别记录 tag 与 push 结果，不会在第一个失败处中断。`ComposePublishOptions` 中的 `ResolveImageDigests`、`WithEnvironment`、`OcIVersion` 和 `InsecureRegistry` 尚未应用。
- `LoadMerged` 按字段逐步合并后置文件：标量由后置值覆盖，映射递归合并，列表追加；服务资源、`command` 和 `entrypoint` 有明确的替换规则。它仍不是 Docker Compose 的完整合并算法；精确规则和不支持的 YAML 标签见[合并语义](docs/merge-semantics.md)。
- `ComposeProjectContext.Profiles` 会在加载项目，以及面向服务的生命周期、检查、镜像、日志、事件和 watch 操作中统一选择服务：未配置 `profiles` 的服务始终会被选择；配置了 profile 的服务会在任一 profile 被激活时被选择。显式指定服务的操作即使未激活该服务的 profile，也可以选择它；选择结果为空时不会退化成操作项目中的全部容器。
- 加载器可能会保留引擎尚未完全应用的字段。`LoadProject` 和 `GenerateAsync` 会通过 `Diagnostics` 返回稳定且不包含字段值的诊断，其中包含来源文件、属性路径、适用时的服务名，以及 `unsupported-field` 或 `partially-supported-field` 类型。默认的 `ComposeValidationMode.Report` 会按已记录的行为继续；`ComposeValidationMode.Strict` 会在任何 Docker Engine 操作前拒绝这些字段。非空的未知项目、服务、build 和 healthcheck 字段也会报告。当自定义 `container_name` 与大于 1 的 `deploy.replicas` 同时配置时会产生诊断，因为扩容后的容器使用自动生成的名称。加载时无法获知操作选项中的副本数覆盖值。服务的 `platform` 即使用作 build 的后备平台也会产生诊断，因为镜像拉取和容器创建不会应用它。长格式 `env_file` 条目、未知依赖选项和忽略的 build 选项会产生诊断；默认资源零值和布尔 `false` 默认值保持静默；`init: false` 除外，它会产生诊断，因为实际使用 daemon 默认值。环境列表中的裸变量名和环境映射中的空值条目会产生诊断，因为尚未实现从调用进程透传环境变量；显式空字符串赋值保持静默。除非显式禁用，否则标量 `healthcheck.test: NONE` 是启用的 shell 检查；列表格式 `[NONE]` 会禁用检查。其他空值/默认值和 `x-*` 扩展不会产生诊断。顶层网络显式声明驱动时会产生诊断，因为引擎使用的 daemon 默认驱动因平台而异。显式空 `command` 和 `entrypoint` 也会产生诊断，因为它们不会清除镜像默认值。标量转换异常及其内部异常不会包含字段值或插值后的值。服务未显式指定网络或网络模式，而引擎会将其连接到自定义项目网络而非隐式默认网络时，也会产生部分支持诊断。诊断不会包含字段值，因为其中可能有凭据或机密。依赖某个 Compose 属性的运行时行为前，请查看 [Compose 字段支持矩阵](docs/compose-field-matrix.md)中的行为说明和诊断覆盖。
- `UpAsync`、`CreateAsync` 和 `StartAsync` 只在所选服务之间安排启动顺序并等待依赖就绪。例如，若 `app` 依赖 `db`，服务名区分大小写，只选 `app` 或同时指定 `app` 和 `DB` 都不会启动或等待 `db`；需要两者时请指定 `Services = ["app", "db"]`。`null` 表示所有已启用的服务，空列表则不执行任何操作。`depends_on` 短格式仍要求通过有效的 Docker 健康检查（包括从镜像继承的检查），没有检查时只要求运行。长格式支持 `service_started`（默认，仅要求运行）、`service_healthy`（必须有健康检查且通过）和 `service_completed_successfully`（以退出码 0 结束）。所有常规副本都须满足条件。所选服务之间存在循环依赖，或启动整个项目时必需依赖缺失或未启用，都会导致失败；`required: false` 允许在依赖不可用或等待超时时发出警告后继续。可用 `DependencyWaitTimeoutSeconds` 限制每项依赖的等待时间，也可以取消操作。
- `DownAsync` 在选定范围内按依赖逆序关闭。显式调用 `RestartAsync` 时，声明了 `restart: true` 且正在运行的依赖方也会重启，设置 `NoDeps` 可禁用此行为。这不会改变 Docker 重启策略，也不会传播自动重启。详见[依赖行为](docs/compose-field-matrix.md#dependency-behavior)。

默认端点在 Windows 是 `npipe://./pipe/docker_engine`，Unix 是 `unix:///var/run/docker.sock`；也可以通过 `SocketPath` 显式指定。

## 从 3.1.0 升级到 4.0.0

ComposeSharp 4.0.0 要求应用以 `net10.0` 为目标框架。请将项目的 `TargetFramework` 改为 `net10.0`，并同步升级正在使用的 ComposeSharp 包。仅安装 .NET 10 SDK 不会改变应用的目标框架。暂时无法升级的应用可继续使用兼容的 3.x 版本。

在 .NET 10 上，`ComposeFileMerger.MergeWithEnv` 会保留显式设置为空的环境变量，不再回退到 `.env` 中的值。依赖注入包使用 Microsoft.Extensions 11.0.1，这是 NuGet 包版本，不要求应用迁移到 .NET 11。

## 从 3.0.0 升级到 3.1.0

3.1.0 版的四个包均支持 .NET 8、9 和 10。如果继续使用 3.x，建议将项目用到的包一并升级。3.1.0 保留了以下默认行为：

- 按服务启动时，如需同时启动依赖，请精确列出两个服务名，例如 `Services = ["app", "db"]`。只选 `app` 不会启动或等待 `db`。
- `ports: ["80"]` 不发布宿主机端口。如需在回环地址上动态分配端口，请使用 `127.0.0.1:0:80`。
- `WatchAsync` 在每个显式指定构建上下文的服务都收到首次变更后结束。如需持续接收通知，请启用 `ComposeWatchOptions.Continuous`。
- `GenerateAsync` 仅返回摘要。只有需要解析后的 YAML 时才启用 `ComposeGenerateOptions.IncludeRenderedYaml`，因为输出可能包含敏感信息。

升级前请确认绑定挂载的源路径已存在。`WatchAsync` 会拒绝 `Prune = true`，`EventsAsync` 改为订阅 Docker 事件，不再轮询容器状态。严格校验会拒绝显式指定的网络驱动，包括 `bridge`。详见 [3.1.0 变更记录](CHANGELOG.md#310---2026-12-14)。

## 从 2.0.0 迁移

`IComposeService.PublishAsync` 现在返回每个服务对应的 `PublishResult`，而不是 `Task`。使用 `await`、将返回值赋给 `Task`，或把方法作为 `Task` 返回型方法使用的源码调用仍兼容。按旧签名编译的二进制文件需要重新编译；需要读取发布结果的调用方可以检查新返回的结果列表。

## 包的边界

| 包 | 何时使用 |
| --- | --- |
| [`ComposeSharp.Api`](https://www.nuget.org/packages/ComposeSharp.Api) | 只需要公共契约、选项、结果和回调。 |
| [`ComposeSharp.Loader`](https://www.nuget.org/packages/ComposeSharp.Loader) | 只需要读取 Compose 文件，不访问 Docker。 |
| [`ComposeSharp.Engine`](https://www.nuget.org/packages/ComposeSharp.Engine) | 需要 `IComposeService` 的 Docker Engine 实现。 |
| [`ComposeSharp.DependencyInjection`](https://www.nuget.org/packages/ComposeSharp.DependencyInjection) | 需要 `AddComposeSharp()` 注册扩展。 |

4.0.0 的四个包均仅面向 .NET 10（`net10.0`）。升级前请先调整应用的目标框架；如果仍需使用 .NET 8 或 9，请继续使用兼容的 3.x 版本。仅安装新版 SDK 不会改变应用的目标框架。

Docker Desktop/daemon 是否可用、访问权限、远程 TLS 与 registry 登录状态仍由运行环境负责。

## 路线图

1. **2.1：Compose 模型正确性** — 插值与合并语义、profiles、服务字段映射、校验错误和测试夹具。
2. **2.2：Docker Engine 覆盖度** — 实现真实 top、Docker 事件流、有明确动作模型的 watch，以及项目配置生成；补全并说明剩余的 publish 选项。
3. **可靠编排** — 依赖与健康就绪、更安全的 reconcile 策略、诊断信息，以及 Windows/Linux Docker 集成测试。

每个阶段的验收标准与明确不做的事项见 [docs/roadmap.md](docs/roadmap.md)；[Compose 字段支持矩阵](docs/compose-field-matrix.md)记录了解析与实际应用的行为；实现任务见 [GitHub Milestones](https://github.com/GaTTGeng/ComposeSharp/milestones)。欢迎用最小 Compose 文件提交 [兼容性问题](https://github.com/GaTTGeng/ComposeSharp/issues/new?template=compose_compatibility_gap.yml)。

## 构建与参与

```powershell
dotnet restore ComposeSharp.sln
dotnet build ComposeSharp.sln --configuration Release --no-restore
dotnet test ComposeSharp.sln --configuration Release --no-build --no-restore
dotnet pack ComposeSharp.sln --configuration Release --no-build --output artifacts/packages
```

- [贡献指南](CONTRIBUTING.md)
- [支持与讨论](SUPPORT.md)
- [安全政策](SECURITY.md)
- [变更日志](CHANGELOG.md)

ComposeSharp 使用 [MIT License](LICENSE)。
