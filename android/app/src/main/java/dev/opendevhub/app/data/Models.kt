package dev.opendevhub.app.data

import kotlinx.serialization.Serializable

@Serializable
data class MobileHealthResponse(
    val status: String = "ok",
    val hostName: String = "",
    val vaultInitialized: Boolean = false,
    val vaultUnlocked: Boolean = false,
    val authenticated: Boolean = false,
)

@Serializable
data class MobileLoginRequest(
    val password: String,
    val rememberMe: Boolean = true,
)

@Serializable
data class MobileLoginResponse(
    val ok: Boolean = false,
    val hostName: String = "",
    val error: String? = null,
)

@Serializable
data class MobileWorkspaceDto(
    val id: String,
    val owner: String,
    val name: String,
    val localPath: String,
    val provider: String = "GitHub",
    val currentBranch: String? = null,
    val changedFilesCount: Int = 0,
)

@Serializable
data class MobileSessionDto(
    val id: String,
    val workspaceId: String,
    val title: String,
    val participantHandles: List<String> = emptyList(),
    val createdAt: String = "",
    val updatedAt: String = "",
    val isRunning: Boolean = false,
    val hasPendingApproval: Boolean = false,
)

@Serializable
data class MobileAgentDto(
    val id: String,
    val handle: String,
    val name: String,
    val driverKind: String = "CliWrapper",
    val modelOrCommand: String = "",
    val cliPresetId: String? = null,
    val approvalPolicy: String = "AskOnWriteAndShell",
    val isCoordinator: Boolean = false,
    val defaultReasoning: String = "Medium",
    val defaultModel: String = "default",
    val models: List<String> = emptyList(),
    val reasoningLevels: List<String> = listOf("Low", "Medium", "High"),
)

@Serializable
data class QuotaBucketDto(
    val label: String = "",
    val percentUsed: Double = 0.0,
    val resetsAt: String? = null,
)

@Serializable
data class ProviderUsageSummaryDto(
    val providerKey: String = "",
    val inputTokens: Long = 0,
    val outputTokens: Long = 0,
    val requestCount: Int = 0,
    val estimatedCostUsd: Double = 0.0,
    val lastUsedAt: String? = null,
    val billingMode: String = "ApiPayAsYouGo",
    val quotaPercentUsed: Double? = null,
    val quotaResetsAt: String? = null,
    val quotaBuckets: List<QuotaBucketDto>? = null,
)

@Serializable
data class MobileBootstrapResponse(
    val hostName: String = "",
    val workspaces: List<MobileWorkspaceDto> = emptyList(),
    val sessions: List<MobileSessionDto> = emptyList(),
    val agents: List<MobileAgentDto> = emptyList(),
    val usage: List<ProviderUsageSummaryDto> = emptyList(),
)

@Serializable
data class MobileCreateSessionRequest(
    val workspaceId: String,
    val title: String? = null,
    val participantHandles: List<String>? = null,
)

@Serializable
data class MobileRenameSessionRequest(
    val title: String,
)

@Serializable
data class AgentEventDto(
    val kind: String = "TextDelta",
    val agentHandle: String = "",
    val text: String? = null,
    val toolName: String? = null,
    val toolInput: String? = null,
    val targetAgentHandle: String? = null,
    val isError: Boolean = false,
    val parentAgentHandle: String? = null,
    val inputTokens: Long? = null,
    val outputTokens: Long? = null,
    val toolCallId: String? = null,
)

@Serializable
data class ToolApprovalRequestDto(
    val agentHandle: String = "",
    val toolName: String = "",
    val summary: String = "",
)

@Serializable
data class SessionTerminalProcessDto(
    val id: String = "",
    val agentHandle: String = "",
    val toolName: String = "",
    val title: String = "",
    val commandLine: String = "",
    val output: String = "",
    val status: String = "Running",
    val exitCode: Int? = null,
)

@Serializable
data class ChatSessionSnapshotDto(
    val sessionId: String = "",
    val timeline: List<AgentEventDto> = emptyList(),
    val isRunning: Boolean = false,
    val isStartingTurn: Boolean = false,
    val workingStatusLabel: String = "",
    val turnStartedAt: String? = null,
    val pendingApproval: ToolApprovalRequestDto? = null,
    val terminals: List<SessionTerminalProcessDto> = emptyList(),
)

@Serializable
data class MobileSessionDetailResponse(
    val session: MobileSessionDto? = null,
    val snapshot: ChatSessionSnapshotDto = ChatSessionSnapshotDto(),
)

@Serializable
data class MobileSendMessageRequest(
    val promptText: String,
    val agentHandle: String? = null,
    val interactionMode: String = "Chat",
    val modelOverride: String? = null,
    val reasoningEffort: String? = null,
    val permissionOverride: String? = null,
)

@Serializable
data class MobileApprovalRequest(
    val approved: Boolean,
)

@Serializable
data class GitFileStatusDto(
    val path: String = "",
    val indexStatus: String = "",
    val workTreeStatus: String = "",
)

@Serializable
data class MobileGitStatusResponse(
    val branch: String = "",
    val ahead: Int = 0,
    val behind: Int = 0,
    val files: List<GitFileStatusDto> = emptyList(),
    val branches: List<String> = emptyList(),
)

@Serializable
data class MobileGitCheckoutRequest(
    val workspaceId: String,
    val branchName: String,
    val createNew: Boolean = false,
)

@Serializable
data class UploadedImageDto(
    val path: String = "",
    val url: String = "",
    val name: String = "",
)
