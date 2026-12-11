# Live Photo Box 使用统计与错误诊断

首页任务统计保存在这台电脑上，离线也能查看。它从安装此功能后完成的任务开始记录。已有历史仍可在原来的历史页查看。

首次使用时，使用统计默认开启。错误诊断、机型和网络地区初始关闭。当前版本没有图形界面开关；命令行可用 `lpb insights status` 查看状态，使用 `lpb insights enable usage` 等命令启用，或使用 `lpb insights disable usage` 等命令关闭。

- **使用统计**包括应用版本、操作、计数、源协议、所选目标和实际输出容器。
- **错误诊断**包括版本、操作、失败阶段、错误类别和经过筛选的证据。应用正常取消时不会产生普通故障报告。
- **机型**是使用统计的附加选项。程序在本机将可识别的机型转成预设代号。编辑时选了移除机型，保存副本时会跳过这项信息。
- **网络地区**是使用统计的附加选项。收集服务可从连接地址判断国家或省州，仅在服务器配置了地区数据库时可用，每天最多保留一条。不会随报告保存完整 IP、城市或坐标。

报告使用随机安装编号关联，因此服务器可在明细保留期内串联同一安装的报告。照片、文件名、路径、原始日志和完整 EXIF 留在电脑上。关闭任一上报类别后，本机清除对应待发记录。当前收集服务没有客户端可调用的按安装删除接口或删除命令；任务和诊断明细按保留期限自动清理，之后只保留不带安装编号的每日汇总。这个过程不会清除首页本机统计。

未发送报告的本机队列上限为 1 MiB，最长保留七天。服务器任务和诊断明细保留 30 天，活跃与地区明细保留 90 天。过期明细可以保留为去掉安装编号的汇总。安装编号和凭证摘要会继续保留，用于验证后续报告。在线日备份保留约七天。恢复时会应用历史删除清单，避免旧备份带回过去已删除的记录。

# Live Photo Box usage statistics and error diagnostics

Home shows statistics from this computer and works offline. It starts counting when this feature is installed. Earlier activity remains available on the History page.

Usage reporting is on by default. Error diagnostics, camera model and network region reporting start off. The current version has no graphical controls for these options. In the CLI, use `lpb insights status`, `lpb insights enable usage` or `lpb insights disable usage`, substituting the category you want to change. Existing choices carry forward.

- **Usage statistics** include the version, operation, counts, source protocol, selected target and actual output containers.
- **Error diagnostics** include the version, operation, failure stage, category and selected evidence. Ordinary cancellation does not generate a fault report.
- **Camera model** is an optional addition to usage statistics. Recognized camera models are mapped to predefined codes on your computer. Removing the camera model in the editor skips collection when saving a copy.
- **Network region** is an optional addition to usage statistics. The service can use your connection address to determine a country or subdivision when a region database is configured, retaining at most one location per day. Reports omit the full IP address, city and coordinates.

A random installation ID links reports, so the server can connect records from the same installation while detailed records are retained. Photos, filenames, paths, full EXIF and raw logs stay on your computer. Turning a reporting category off clears its queued records. The collector has no client-callable delete endpoint or deletion command. Task and diagnostic details expire automatically; afterward, only daily totals without installation IDs remain. Local Home statistics remain available.

The local outbox is limited to 1 MiB and seven days. The server retains task and error details for 30 days and activity and region details for 90 days. Expired details can become aggregates without installation IDs. Installation IDs and credential hashes are retained to verify future reports. Daily online backups are kept for about seven days. Restoration applies the historical deletion list so earlier backups cannot bring back records that were previously removed.
