package dev.opendevhub.app.ui.screens

import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.AddBox
import androidx.compose.material.icons.outlined.DeleteOutline
import androidx.compose.material.icons.outlined.LaptopMac
import androidx.compose.material.icons.outlined.Search
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowRight
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.Terminal
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.opendevhub.app.data.MobileSessionDto
import dev.opendevhub.app.data.MobileWorkspaceDto
import dev.opendevhub.app.ui.HubUiState
import dev.opendevhub.app.ui.components.CircularGlassButton
import dev.opendevhub.app.ui.components.HubBrandIcon
import dev.opendevhub.app.ui.components.TimeFormatters
import dev.opendevhub.app.ui.components.TwoLineMenuIcon
import dev.opendevhub.app.ui.theme.LocalHubPalette

private const val DEFAULT_VISIBLE_SESSIONS = 6

@Composable
fun HubDrawerContent(
    state: HubUiState,
    onCloseDrawer: () -> Unit,
    onSearchChange: (String) -> Unit,
    onNewChat: (workspaceId: String?) -> Unit,
    onSelectSession: (String) -> Unit,
    onDeleteSession: (String) -> Unit,
    onToggleWorkspaceCollapsed: (String) -> Unit,
    onToggleWorkspaceShowAll: (String) -> Unit,
    onOpenSettings: () -> Unit,
) {
    val palette = LocalHubPalette.current
    val query = state.searchQuery.trim().lowercase()

    Column(
        modifier = Modifier
            .fillMaxHeight()
            .fillMaxWidth()
            .background(palette.canvas)
            .systemBarsPadding()
            .padding(horizontal = 16.dp, vertical = 12.dp),
    ) {
        // Header: App icon + Open Dev Hub + circular close drawer button
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            HubBrandIcon(size = 30.dp)
            Spacer(Modifier.width(10.dp))
            Text(
                text = "Open Dev Hub",
                color = palette.inkPrimary,
                fontSize = 20.sp,
                fontWeight = FontWeight.SemiBold,
                modifier = Modifier.weight(1f),
            )
            CircularGlassButton(onClick = onCloseDrawer, size = 38.dp) {
                TwoLineMenuIcon(tint = palette.inkPrimary)
            }
        }

        Spacer(Modifier.height(16.dp))

        // Search pill
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .height(42.dp)
                .clip(RoundedCornerShape(14.dp))
                .background(palette.surfaceSubtle)
                .padding(horizontal = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = Icons.Outlined.Search,
                contentDescription = "Search",
                tint = palette.inkTertiary,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(8.dp))
            Box(modifier = Modifier.weight(1f)) {
                if (state.searchQuery.isEmpty()) {
                    Text(
                        text = "Search conversations",
                        color = palette.inkTertiary,
                        fontSize = 14.sp,
                    )
                }
                BasicTextField(
                    value = state.searchQuery,
                    onValueChange = onSearchChange,
                    singleLine = true,
                    textStyle = TextStyle(
                        color = palette.inkPrimary,
                        fontSize = 14.sp,
                    ),
                    cursorBrush = SolidColor(palette.accent),
                    modifier = Modifier.fillMaxWidth(),
                )
            }
        }

        Spacer(Modifier.height(14.dp))

        // + New Chat button
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(12.dp))
                .clickable {
                    onNewChat(null)
                    onCloseDrawer()
                }
                .padding(horizontal = 6.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = Icons.Outlined.AddBox,
                contentDescription = "New Chat",
                tint = palette.inkPrimary,
                modifier = Modifier.size(20.dp),
            )
            Spacer(Modifier.width(10.dp))
            Text(
                text = "New Chat",
                color = palette.inkPrimary,
                fontSize = 15.sp,
                fontWeight = FontWeight.Medium,
            )
        }

        Spacer(Modifier.height(8.dp))

        // Workspace-grouped sessions
        LazyColumn(
            modifier = Modifier.weight(1f),
            verticalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            if (state.workspaces.isEmpty()) {
                item {
                    Text(
                        text = "No workspaces registered yet.\nClone a repo in Open Dev Hub to start.",
                        color = palette.inkSecondary,
                        fontSize = 13.sp,
                        lineHeight = 19.sp,
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 16.dp),
                    )
                }
            } else {
                items(state.workspaces, key = { it.id }) { workspace ->
                    val wsSessions = state.sessions
                        .filter { it.workspaceId.equals(workspace.id, ignoreCase = true) }
                        .filter { query.isEmpty() || it.title.lowercase().contains(query) }

                    if (query.isNotEmpty() && wsSessions.isEmpty()) return@items

                    WorkspaceSection(
                        workspace = workspace,
                        sessions = wsSessions,
                        activeSessionId = state.activeSessionId,
                        isCollapsed = state.collapsedWorkspaces.contains(workspace.id),
                        isExpandedAll = state.expandedWorkspaces.contains(workspace.id),
                        onToggleCollapsed = { onToggleWorkspaceCollapsed(workspace.id) },
                        onToggleShowAll = { onToggleWorkspaceShowAll(workspace.id) },
                        onNewChatInWorkspace = {
                            onNewChat(workspace.id)
                            onCloseDrawer()
                        },
                        onSelectSession = { id ->
                            onSelectSession(id)
                            onCloseDrawer()
                        },
                        onDeleteSession = onDeleteSession,
                    )
                }
            }
        }

        Spacer(Modifier.height(10.dp))

        // Bottom bar: Settings gear button + Connected to Hub host
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            CircularGlassButton(
                onClick = {
                    onOpenSettings()
                    onCloseDrawer()
                },
                size = 42.dp,
            ) {
                Icon(
                    imageVector = Icons.Outlined.Settings,
                    contentDescription = "Settings",
                    tint = palette.inkPrimary,
                    modifier = Modifier.size(20.dp),
                )
            }

            Spacer(Modifier.weight(1f))

            Column(horizontalAlignment = Alignment.End) {
                Text(
                    text = "Connected to Hub",
                    color = palette.inkSecondary,
                    fontSize = 11.sp,
                )
                Text(
                    text = state.hostName.ifBlank { state.serverUrl.removePrefix("http://").removePrefix("https://") },
                    color = palette.inkPrimary,
                    fontSize = 13.sp,
                    fontFamily = FontFamily.Monospace,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun WorkspaceSection(
    workspace: MobileWorkspaceDto,
    sessions: List<MobileSessionDto>,
    activeSessionId: String?,
    isCollapsed: Boolean,
    isExpandedAll: Boolean,
    onToggleCollapsed: () -> Unit,
    onToggleShowAll: () -> Unit,
    onNewChatInWorkspace: () -> Unit,
    onSelectSession: (String) -> Unit,
    onDeleteSession: (String) -> Unit,
) {
    val palette = LocalHubPalette.current

    Column(modifier = Modifier.fillMaxWidth()) {
        // Workspace header row
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(10.dp))
                .clickable(onClick = onToggleCollapsed)
                .padding(horizontal = 4.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = Icons.Outlined.LaptopMac,
                contentDescription = null,
                tint = palette.inkPrimary,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(8.dp))
            Text(
                text = workspace.name,
                color = palette.inkPrimary,
                fontSize = 15.sp,
                fontWeight = FontWeight.SemiBold,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier.weight(1f),
            )
            if (workspace.changedFilesCount > 0) {
                Text(
                    text = "+${workspace.changedFilesCount}",
                    color = palette.diffAdd,
                    fontSize = 11.sp,
                    fontWeight = FontWeight.Medium,
                    modifier = Modifier.padding(end = 6.dp),
                )
            }
            Icon(
                imageVector = if (isCollapsed) Icons.AutoMirrored.Rounded.KeyboardArrowRight else Icons.Rounded.KeyboardArrowDown,
                contentDescription = if (isCollapsed) "Expand" else "Collapse",
                tint = palette.inkSecondary,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(6.dp))
            Box(
                modifier = Modifier
                    .size(26.dp)
                    .clip(CircleShape)
                    .background(palette.surfaceSubtle)
                    .border(1.dp, palette.glassBorder, CircleShape)
                    .clickable(onClick = onNewChatInWorkspace),
                contentAlignment = Alignment.Center,
            ) {
                Icon(
                    imageVector = Icons.Rounded.Add,
                    contentDescription = "New chat in ${workspace.name}",
                    tint = palette.inkPrimary,
                    modifier = Modifier.size(15.dp),
                )
            }
        }

        if (!isCollapsed) {
            val visible = if (isExpandedAll) sessions else sessions.take(DEFAULT_VISIBLE_SESSIONS)
            visible.forEach { session ->
                var showMenu by remember(session.id) { mutableStateOf(false) }
                val isSelected = session.id == activeSessionId

                Box(modifier = Modifier.fillMaxWidth()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(12.dp))
                            .background(if (isSelected) palette.selectedRowBg else palette.canvas)
                            .combinedClickable(
                                onClick = { onSelectSession(session.id) },
                                onLongClick = { showMenu = true },
                            )
                            .padding(horizontal = 12.dp, vertical = 10.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        when {
                            session.hasPendingApproval -> {
                                Box(
                                    modifier = Modifier
                                        .size(8.dp)
                                        .clip(CircleShape)
                                        .background(palette.warningInk),
                                )
                            }

                            session.isRunning -> {
                                Box(
                                    modifier = Modifier
                                        .size(8.dp)
                                        .clip(CircleShape)
                                        .background(palette.accent),
                                )
                            }

                            else -> {
                                Icon(
                                    imageVector = Icons.Rounded.Terminal,
                                    contentDescription = null,
                                    tint = palette.inkTertiary,
                                    modifier = Modifier.size(15.dp),
                                )
                            }
                        }

                        Spacer(Modifier.width(10.dp))

                        Text(
                            text = session.title.ifBlank { "New session" },
                            color = palette.inkPrimary,
                            fontSize = 14.sp,
                            fontWeight = if (isSelected) FontWeight.Medium else FontWeight.Normal,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f),
                        )

                        Spacer(Modifier.width(8.dp))

                        Text(
                            text = TimeFormatters.relativeShort(session.updatedAt),
                            color = palette.inkTertiary,
                            fontSize = 12.sp,
                        )
                    }

                    DropdownMenu(
                        expanded = showMenu,
                        onDismissRequest = { showMenu = false },
                    ) {
                        DropdownMenuItem(
                            text = { Text("Delete chat", color = palette.diffRemove) },
                            leadingIcon = {
                                Icon(
                                    imageVector = Icons.Outlined.DeleteOutline,
                                    contentDescription = null,
                                    tint = palette.diffRemove,
                                )
                            },
                            onClick = {
                                showMenu = false
                                onDeleteSession(session.id)
                            },
                        )
                    }
                }
            }

            if (sessions.size > DEFAULT_VISIBLE_SESSIONS) {
                val remaining = sessions.size - DEFAULT_VISIBLE_SESSIONS
                Row(
                    modifier = Modifier
                        .clip(RoundedCornerShape(8.dp))
                        .clickable(onClick = onToggleShowAll)
                        .padding(horizontal = 12.dp, vertical = 6.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        text = if (isExpandedAll) "Show less" else "Show $remaining more",
                        color = palette.inkSecondary,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                    )
                    Spacer(Modifier.width(4.dp))
                    Icon(
                        imageVector = Icons.Rounded.KeyboardArrowDown,
                        contentDescription = null,
                        tint = palette.inkSecondary,
                        modifier = Modifier.size(14.dp),
                    )
                }
            }
        }
    }
}
