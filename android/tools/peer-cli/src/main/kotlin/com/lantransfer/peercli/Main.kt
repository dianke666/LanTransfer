package com.lantransfer.peercli

import com.lantransfer.domain.AddressRules
import com.lantransfer.domain.Ipv4
import kotlinx.coroutines.runBlocking
import java.nio.file.Path
import java.nio.file.Paths
import kotlin.system.exitProcess

// JVM 命令行对端（interop-tests/README.md）：用 Android 端真实的 Protocol / Domain / Engine，经 stdin / stdout 的
// JSON Lines 控制接口由场景脚本驱动。启动参数：
//   --address 192.168.77.N   本端的虚拟局域网地址（实际套接字使用 127.0.77.N）
//   --work <目录>            工作目录：received/（接收目录）、texts/（收到的文字）、cache/、peer.log
//   --name <名称>            设备显示名称（默认 peer-jvm）

internal class Options(val address: Ipv4, val work: Path, val name: String) {
    companion object {
        fun parse(args: Array<String>): Options {
            var address: Ipv4? = null
            var work: Path? = null
            var name = "peer-jvm"
            var i = 0
            while (i < args.size) {
                val value = args.getOrNull(i + 1) ?: throw IllegalArgumentException("missing value for ${args[i]}")
                when (args[i]) {
                    "--address" -> address = AddressRules.parseIpv4(value)?.takeIf { AddressMap.isVirtual(it) }
                        ?: throw IllegalArgumentException("--address must be 192.168.77.1-254")
                    "--work" -> work = Paths.get(value).toAbsolutePath()
                    "--name" -> name = value
                    else -> throw IllegalArgumentException("unknown option ${args[i]}")
                }
                i += 2
            }
            return Options(
                address ?: throw IllegalArgumentException("--address is required"),
                work ?: throw IllegalArgumentException("--work is required"),
                name,
            )
        }
    }
}

fun main(args: Array<String>) {
    val options = try {
        Options.parse(args)
    } catch (e: IllegalArgumentException) {
        System.err.println("peer-cli: ${e.message}")
        System.err.println("usage: peer-cli --address 192.168.77.N --work <dir> [--name <name>]")
        exitProcess(2)
    }
    val code = runBlocking { PeerCli(options).run() }
    exitProcess(code)
}
