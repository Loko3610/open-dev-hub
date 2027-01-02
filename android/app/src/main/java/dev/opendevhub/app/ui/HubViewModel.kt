package dev.opendevhub.app.ui

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import dev.opendevhub.app.data.ApiException
import dev.opendevhub.app.data.ChatSessionSnapshotDto
import dev.opendevhub.app.data.MobileAgentDto
import dev.opendevhub.app.data.MobileGitStatusResponse
import dev.opendevhub.app.data.MobileSendMessageRequest
import dev.opendevhub.app.data.MobileSessionDto
import dev.opendevhub.app.data.MobileWorkspaceDto
import dev.opendevhub.app.data.OpenDevHubApi
import dev.opendevhub.app.data.PreferencesStore
import dev.opendevhub.app.data.ProviderUsageSummaryDto
import dev.opendevhub.app.data.SimpleCookieJar
import dev.opendevhub.app.data.UnauthorizedException
import dev.opendevhub.app.data.UploadedImageDto
import dev.opendevhub.app.ui.theme.ThemePreference
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.catch
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class HubUiState(
    val isCheckingSession: Boolean = true,
    val isAuthenticated: Boolean = false,
    val serverUrl: String = "",
    val hostName: String = "",
    val themePreference: ThemePreference = ThemePreference.LIGHT,
    val isBusy: Boolean = false,
    val errorMessage: String? = null,
    val workspaces: List<MobileWorkspaceDto> = emptyList(),
    val sessions: List<MobileSessionDto> = emptyList(),
    val agents: List<MobileAgentDto> = emptyList(),
    val usage: List<ProviderUsageSummaryDto> = emptyList(),
    val activeSessionId: String? = null,
    val activeSession: MobileSessionDto? = null,
    val snapshot: ChatSessionSnapshotDto = ChatSessionSnapshotDto(),
    val gitStatus: MobileGitStatusResponse? = null,
    val searchQuery: String = "",
    val collapsedWorkspaces: Set<String> = emptySet(),
    val expandedWorkspaces: Set<String> = emptySet(),
    val draftPrompt: String = "",
    val selectedAgentHandle: String? = null,
    val selectedModel: String? = null,
    val selectedReasoning: String = "Medium",
    val interactionMode: String = "Chat",
    val permissionOverride: String = "AskOnWriteAndShell",
    val attachedImages: List<UploadedImageDto> = emptyList(),
    val isUploadingImage: Boolean = false,
    val showSettings: Boolean = false,
) {
    val activeWorkspace: MobileWorkspaceDto?
        get() {
            val wsId = activeSession?.workspaceId ?: return workspaces.firstOrNull()
            return workspaces.firstOrNull { it.id.equals(wsId, ignoreCase = true) }
        }

    val selectedAgent: MobileAgentDto?
        get() = agents.firstOrNull { it.handle.equals(selectedAgentHandle, ignoreCase = true) }
            ?: agents.firstOrNull { it.isCoordinator }
            ?: agents.firstOrNull()

    val primaryQuotaPercent: Int?
        get() {
            val withQuota = usage.firstOrNull { it.quotaPercentUsed != null }
            return withQuota?.quotaPercentUsed?.toInt()?.coerceIn(0, 100)
        }
}

class HubViewModel(application: Application) : AndroidViewModel(application) {
    private val prefs = PreferencesStore(application)
    private val cookieJar = SimpleCookieJar { header ->
        viewModelScope.launch { prefs.saveSessionCookie(header) }
    }
    private val api = OpenDevHubApi(cookieJar)

    private val _uiState = MutableStateFlow(HubUiState())
    val uiState: StateFlow<HubUiState> = _uiState.asStateFlow()

    private var streamJob: Job? = null

    init {
        viewModelScope.launch {
            val saved = prefs.getSettings()
            _uiState.update {
                it.copy(
                    serverUrl = saved.serverUrl,
                    hostName = saved.hostName,
                    themePreference = saved.themePreference,
                )
            }
            if (saved.serverUrl.isNotBlank() && saved.sessionCookie.isNotBlank()) {
                api.configure(saved.serverUrl, saved.sessionCookie)
                try {
                    loadBootstrapAndSelect(saved.lastSessionId)
                    _uiState.update { it.copy(isAuthenticated = true, isCheckingSession = false) }
                } catch (_: UnauthorizedException) {
                    prefs.clearSessionCookie()
                    _uiState.update { it.copy(isAuthenticated = false, isCheckingSession = false) }
                } catch (_: Exception) {
                    _uiState.update { it.copy(isAuthenticated = false, isCheckingSession = false) }
                }
            } else {
                _uiState.update { it.copy(isCheckingSession = false) }
            }
        }
    }

    fun clearError() {
        _uiState.update { it.copy(errorMessage = null) }
    }

    fun login(serverUrl: String, password: String) {
        val normalized = OpenDevHubApi.normalizeBaseUrl(serverUrl)
        if (normalized.isBlank()) {
            _uiState.update { it.copy(errorMessage = "Please enter your Open Dev Hub server URL.") }
            return
        }
        if (password.isBlank()) {
            _uiState.update { it.copy(errorMessage = "Please enter your master password.") }
            return
        }

        viewModelScope.launch {
            _uiState.update { it.copy(isBusy = true, errorMessage = null, serverUrl = normalized) }
            try {
                val res = api.login(normalized, password, rememberMe = true)
                prefs.saveConnection(normalized, res.hostName, api.currentCookieHeader())
                _uiState.update {
                    it.copy(
                        isAuthenticated = true,
                        hostName = res.hostName,
                        serverUrl = normalized,
                    )
                }
                loadBootstrapAndSelect(null)
            } catch (ex: ApiException) {
                _uiState.update { it.copy(errorMessage = ex.message) }
            } catch (ex: Exception) {
                _uiState.update {
                    it.copy(errorMessage = ex.message ?: "Unable to connect to $normalized")
                }
            } finally {
                _uiState.update { it.copy(isBusy = false) }
            }
        }
    }

    fun logout() {
        streamJob?.cancel()
        viewModelScope.launch {
            runCatching { api.logout() }
            prefs.clearSessionCookie()
            _uiState.update {
                HubUiState(
                    isCheckingSession = false,
                    isAuthenticated = false,
                    serverUrl = it.serverUrl,
                    themePreference = it.themePreference,
                )
            }
        }
    }

    fun refreshBootstrap() {
        viewModelScope.launch {
            try {
                loadBootstrapAndSelect(_uiState.value.activeSessionId)
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Refresh failed") }
            }
        }
    }

    private suspend fun loadBootstrapAndSelect(preferredSessionId: String?) {
        val boot = api.bootstrap()
        val current = _uiState.value
        val defaultAgent = current.selectedAgent
            ?: boot.agents.firstOrNull { it.isCoordinator }
            ?: boot.agents.firstOrNull()

        val chosenSessionId = preferredSessionId
            ?.takeIf { id -> boot.sessions.any { it.id == id } }
            ?: boot.sessions.firstOrNull()?.id

        _uiState.update { state ->
            state.copy(
                hostName = boot.hostName.ifBlank { state.hostName },
                workspaces = boot.workspaces,
                sessions = boot.sessions,
                agents = boot.agents,
                usage = boot.usage,
                selectedAgentHandle = state.selectedAgentHandle ?: defaultAgent?.handle,
                selectedModel = state.selectedModel ?: defaultAgent?.defaultModel,
                selectedReasoning = state.selectedReasoning.ifBlank {
                    defaultAgent?.defaultReasoning ?: "Medium"
                },
                permissionOverride = state.permissionOverride.ifBlank {
                    defaultAgent?.approvalPolicy ?: "AskOnWriteAndShell"
                },
            )
        }

        if (chosenSessionId != null) {
            selectSession(chosenSessionId)
        } else if (boot.workspaces.isNotEmpty()) {
            loadGitStatus(boot.workspaces.first().id)
        }
    }

    fun selectSession(sessionId: String) {
        val session = _uiState.value.sessions.firstOrNull { it.id == sessionId }
        _uiState.update {
            it.copy(
                activeSessionId = sessionId,
                activeSession = session,
                showSettings = false,
            )
        }
        viewModelScope.launch { prefs.saveLastSessionId(sessionId) }
        session?.workspaceId?.let { loadGitStatus(it) }
        startSessionStream(sessionId)
    }

    private fun startSessionStream(sessionId: String) {
        streamJob?.cancel()
        streamJob = viewModelScope.launch {
            try {
                val initial = api.getSessionDetail(sessionId)
                applySessionDetail(initial)
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
                return@launch
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message) }
            }

            api.streamSession(sessionId)
                .catch { ex ->
                    if (ex is UnauthorizedException) {
                        handleUnauthorized()
                    }
                }
                .collect { detail ->
                    applySessionDetail(detail)
                }
        }
    }

    private fun applySessionDetail(detail: dev.opendevhub.app.data.MobileSessionDetailResponse) {
        _uiState.update { state ->
            val updatedSession = detail.session ?: state.activeSession
            val updatedSessions = if (updatedSession != null) {
                state.sessions.map { if (it.id == updatedSession.id) updatedSession else it }
            } else {
                state.sessions
            }
            state.copy(
                activeSession = updatedSession,
                sessions = updatedSessions,
                snapshot = detail.snapshot,
            )
        }
    }

    fun createNewSession(workspaceId: String? = null) {
        val targetWs = workspaceId
            ?: _uiState.value.activeWorkspace?.id
            ?: _uiState.value.workspaces.firstOrNull()?.id
            ?: return

        viewModelScope.launch {
            try {
                val created = api.createSession(targetWs)
                _uiState.update { state ->
                    state.copy(sessions = listOf(created) + state.sessions)
                }
                selectSession(created.id)
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Failed to create chat") }
            }
        }
    }

    fun deleteSession(sessionId: String) {
        viewModelScope.launch {
            try {
                api.deleteSession(sessionId)
                val remaining = _uiState.value.sessions.filterNot { it.id == sessionId }
                val wasActive = _uiState.value.activeSessionId == sessionId
                _uiState.update { state ->
                    state.copy(
                        sessions = remaining,
                        activeSessionId = if (wasActive) remaining.firstOrNull()?.id else state.activeSessionId,
                        activeSession = if (wasActive) remaining.firstOrNull() else state.activeSession,
                        snapshot = if (wasActive && remaining.isEmpty()) ChatSessionSnapshotDto() else state.snapshot,
                    )
                }
                if (wasActive) {
                    val nextId = remaining.firstOrNull()?.id
                    if (nextId != null) startSessionStream(nextId) else streamJob?.cancel()
                }
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Failed to delete chat") }
            }
        }
    }

    fun updateDraft(text: String) {
        _uiState.update { it.copy(draftPrompt = text) }
    }

    fun updateSearchQuery(query: String) {
        _uiState.update { it.copy(searchQuery = query) }
    }

    fun toggleWorkspaceCollapsed(workspaceId: String) {
        _uiState.update { state ->
            val next = state.collapsedWorkspaces.toMutableSet()
            if (!next.add(workspaceId)) next.remove(workspaceId)
            state.copy(collapsedWorkspaces = next)
        }
    }

    fun toggleWorkspaceShowAll(workspaceId: String) {
        _uiState.update { state ->
            val next = state.expandedWorkspaces.toMutableSet()
            if (!next.add(workspaceId)) next.remove(workspaceId)
            state.copy(expandedWorkspaces = next)
        }
    }

    fun selectAgent(agent: MobileAgentDto) {
        _uiState.update {
            it.copy(
                selectedAgentHandle = agent.handle,
                selectedModel = agent.defaultModel,
                selectedReasoning = agent.defaultReasoning,
                permissionOverride = agent.approvalPolicy,
            )
        }
    }

    fun selectModel(model: String) {
        _uiState.update { it.copy(selectedModel = model) }
    }

    fun selectReasoning(level: String) {
        _uiState.update { it.copy(selectedReasoning = level) }
    }

    fun selectInteractionMode(mode: String) {
        _uiState.update { it.copy(interactionMode = mode) }
    }

    fun selectPermission(policy: String) {
        _uiState.update { it.copy(permissionOverride = policy) }
    }

    fun removeAttachedImage(path: String) {
        _uiState.update { state ->
            state.copy(attachedImages = state.attachedImages.filterNot { it.path == path })
        }
    }

    fun uploadImage(bytes: ByteArray, fileName: String, mimeType: String) {
        viewModelScope.launch {
            _uiState.update { it.copy(isUploadingImage = true) }
            try {
                val uploaded = api.uploadImage(bytes, fileName, mimeType)
                _uiState.update { state ->
                    state.copy(attachedImages = state.attachedImages + uploaded)
                }
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Image upload failed") }
            } finally {
                _uiState.update { it.copy(isUploadingImage = false) }
            }
        }
    }

    fun sendMessage() {
        val state = _uiState.value
        val prompt = state.draftPrompt.trim()
        if (prompt.isBlank() && state.attachedImages.isEmpty()) return

        viewModelScope.launch {
            var sessionId = state.activeSessionId
            if (sessionId == null) {
                val wsId = state.workspaces.firstOrNull()?.id
                if (wsId == null) {
                    _uiState.update { it.copy(errorMessage = "No workspace available. Clone a repo in Open Dev Hub first.") }
                    return@launch
                }
                try {
                    val created = api.createSession(wsId)
                    sessionId = created.id
                    _uiState.update { s ->
                        s.copy(
                            sessions = listOf(created) + s.sessions,
                            activeSessionId = created.id,
                            activeSession = created,
                        )
                    }
                    startSessionStream(created.id)
                } catch (ex: Exception) {
                    _uiState.update { it.copy(errorMessage = ex.message ?: "Could not start session") }
                    return@launch
                }
            }

            val fullPrompt = buildString {
                if (prompt.isNotBlank()) append(prompt)
                if (state.attachedImages.isNotEmpty()) {
                    if (isNotEmpty()) append("\n\n")
                    append("[Attached images - inspect using read_file]:\n")
                    state.attachedImages.forEach { img ->
                        append("- ${img.path}\n")
                    }
                }
            }.trim()

            val agent = state.selectedAgent
            val modelOverride = state.selectedModel?.takeUnless {
                it.startsWith("Default (", ignoreCase = true) || it.equals("default", ignoreCase = true)
            }

            _uiState.update { it.copy(draftPrompt = "", attachedImages = emptyList()) }
            try {
                api.sendMessage(
                    sessionId,
                    MobileSendMessageRequest(
                        promptText = fullPrompt,
                        agentHandle = agent?.handle,
                        interactionMode = state.interactionMode,
                        modelOverride = modelOverride,
                        reasoningEffort = state.selectedReasoning,
                        permissionOverride = state.permissionOverride,
                    ),
                )
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Failed to send message") }
            }
        }
    }

    fun cancelTurn() {
        val sessionId = _uiState.value.activeSessionId ?: return
        viewModelScope.launch {
            runCatching { api.cancelTurn(sessionId) }
        }
    }

    fun resolveApproval(approved: Boolean) {
        val sessionId = _uiState.value.activeSessionId ?: return
        viewModelScope.launch {
            try {
                api.resolveApproval(sessionId, approved)
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Approval action failed") }
            }
        }
    }

    fun loadGitStatus(workspaceId: String) {
        viewModelScope.launch {
            runCatching { api.getGitStatus(workspaceId) }
                .onSuccess { status ->
                    _uiState.update { it.copy(gitStatus = status) }
                }
        }
    }

    fun checkoutBranch(branchName: String, createNew: Boolean = false) {
        val wsId = _uiState.value.activeWorkspace?.id ?: return
        viewModelScope.launch {
            try {
                api.checkoutBranch(wsId, branchName, createNew)
                loadGitStatus(wsId)
                refreshBootstrap()
            } catch (_: UnauthorizedException) {
                handleUnauthorized()
            } catch (ex: Exception) {
                _uiState.update { it.copy(errorMessage = ex.message ?: "Branch switch failed") }
            }
        }
    }

    fun openSettings(open: Boolean) {
        _uiState.update { it.copy(showSettings = open) }
    }

    fun setTheme(theme: ThemePreference) {
        _uiState.update { it.copy(themePreference = theme) }
        viewModelScope.launch { prefs.saveTheme(theme) }
    }

    private fun handleUnauthorized() {
        streamJob?.cancel()
        api.clearSession()
        viewModelScope.launch { prefs.clearSessionCookie() }
        _uiState.update {
            it.copy(
                isAuthenticated = false,
                errorMessage = "Session expired. Please unlock with your master password.",
            )
        }
    }
}
