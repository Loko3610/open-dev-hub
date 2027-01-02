package dev.opendevhub.app

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.width
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DrawerValue
import androidx.compose.material3.ModalDrawerSheet
import androidx.compose.material3.ModalNavigationDrawer
import androidx.compose.material3.rememberDrawerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import dev.opendevhub.app.ui.HubViewModel
import dev.opendevhub.app.ui.screens.ChatScreen
import dev.opendevhub.app.ui.screens.HubDrawerContent
import dev.opendevhub.app.ui.screens.LoginScreen
import dev.opendevhub.app.ui.screens.SettingsScreen
import dev.opendevhub.app.ui.theme.LocalHubPalette
import dev.opendevhub.app.ui.theme.OpenDevHubTheme
import dev.opendevhub.app.ui.theme.ThemePreference
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private val viewModel: HubViewModel by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.auto(
                android.graphics.Color.TRANSPARENT,
                android.graphics.Color.TRANSPARENT,
            ),
            navigationBarStyle = SystemBarStyle.auto(
                android.graphics.Color.TRANSPARENT,
                android.graphics.Color.TRANSPARENT,
            ),
        )

        setContent {
            val state by viewModel.uiState.collectAsStateWithLifecycle()

            OpenDevHubTheme(themePreference = state.themePreference) {
                OpenDevHubRoot(viewModel = viewModel)
            }
        }
    }
}

@Composable
private fun OpenDevHubRoot(viewModel: HubViewModel) {
    val state by viewModel.uiState.collectAsStateWithLifecycle()
    val palette = LocalHubPalette.current
    val drawerState = rememberDrawerState(initialValue = DrawerValue.Closed)
    val scope = rememberCoroutineScope()

    LaunchedEffect(state.isAuthenticated) {
        if (!state.isAuthenticated && drawerState.isOpen) {
            drawerState.close()
        }
    }

    when {
        state.isCheckingSession -> {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(palette.canvas),
                contentAlignment = Alignment.Center,
            ) {
                CircularProgressIndicator(color = palette.accent)
            }
        }

        !state.isAuthenticated -> {
            LoginScreen(
                initialServerUrl = state.serverUrl,
                isBusy = state.isBusy,
                errorMessage = state.errorMessage,
                onLogin = viewModel::login,
            )
        }

        state.showSettings -> {
            SettingsScreen(
                state = state,
                onBack = { viewModel.openSettings(false) },
                onSelectTheme = viewModel::setTheme,
                onLogout = viewModel::logout,
            )
        }

        else -> {
            ModalNavigationDrawer(
                drawerState = drawerState,
                drawerContent = {
                    ModalDrawerSheet(
                        modifier = Modifier.width(316.dp),
                        drawerContainerColor = palette.canvas,
                    ) {
                        HubDrawerContent(
                            state = state,
                            onCloseDrawer = { scope.launch { drawerState.close() } },
                            onSearchChange = viewModel::updateSearchQuery,
                            onNewChat = viewModel::createNewSession,
                            onSelectSession = viewModel::selectSession,
                            onDeleteSession = viewModel::deleteSession,
                            onToggleWorkspaceCollapsed = viewModel::toggleWorkspaceCollapsed,
                            onToggleWorkspaceShowAll = viewModel::toggleWorkspaceShowAll,
                            onOpenSettings = { viewModel.openSettings(true) },
                        )
                    }
                },
            ) {
                ChatScreen(
                    state = state,
                    onOpenDrawer = { scope.launch { drawerState.open() } },
                    onRefresh = viewModel::refreshBootstrap,
                    onDraftChange = viewModel::updateDraft,
                    onSend = viewModel::sendMessage,
                    onCancel = viewModel::cancelTurn,
                    onResolveApproval = viewModel::resolveApproval,
                    onSelectAgent = { handle ->
                        state.agents.firstOrNull { it.handle.equals(handle, ignoreCase = true) }
                            ?.let(viewModel::selectAgent)
                    },
                    onSelectModel = viewModel::selectModel,
                    onSelectReasoning = viewModel::selectReasoning,
                    onSelectMode = viewModel::selectInteractionMode,
                    onSelectPermission = viewModel::selectPermission,
                    onCheckoutBranch = { branch -> viewModel.checkoutBranch(branch) },
                    onUploadImage = viewModel::uploadImage,
                    onRemoveAttachedImage = viewModel::removeAttachedImage,
                    onDismissError = viewModel::clearError,
                )
            }
        }
    }
}
