package dev.opendevhub.app.ui.screens

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.AccountTree
import androidx.compose.material.icons.outlined.AutoAwesome
import androidx.compose.material.icons.outlined.Bolt
import androidx.compose.material.icons.outlined.Build
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.Image
import androidx.compose.material.icons.outlined.LaptopMac
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Shield
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.ArrowUpward
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.Stop
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.opendevhub.app.data.AgentEventDto
import dev.opendevhub.app.data.ToolApprovalRequestDto
import dev.opendevhub.app.ui.HubUiState
import dev.opendevhub.app.ui.components.CircularGlassButton
import dev.opendevhub.app.ui.components.GlassPopoverMenu
import dev.opendevhub.app.ui.components.HubBrandIcon
import dev.opendevhub.app.ui.components.MarkdownText
import dev.opendevhub.app.ui.components.PopoverOption
import dev.opendevhub.app.ui.components.PopoverSection
import dev.opendevhub.app.ui.components.TimeFormatters
import dev.opendevhub.app.ui.components.TwoLineMenuIcon
import dev.opendevhub.app.ui.theme.LocalHubPalette

private enum class ActivePopover { NONE, MODEL, REASONING, MODE, PERMISSION, BRANCH }

@Composable
fun ChatScreen(
    state: HubUiState,
    onOpenDrawer: () -> Unit,
    onRefresh: () -> Unit,
    onDraftChange: (String) -> Unit,
    onSend: () -> Unit,
    onCancel: () -> Unit,
    onResolveApproval: (Boolean) -> Unit,
    onSelectAgent: (String) -> Unit,
    onSelectModel: (String) -> Unit,
    onSelectReasoning: (String) -> Unit,
    onSelectMode: (String) -> Unit,
    onSelectPermission: (String) -> Unit,
    onCheckoutBranch: (String) -> Unit,
    onUploadImage: (bytes: ByteArray, fileName: String, mimeType: String) -> Unit,
    onRemoveAttachedImage: (String) -> Unit,
    onDismissError: () -> Unit,
) {
    val palette = LocalHubPalette.current
    val context = LocalContext.current
    val listState = rememberLazyListState()
    var activePopover by remember { mutableStateOf(ActivePopover.NONE) }

    val imagePicker = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.PickVisualMedia(),
    ) { uri ->
        if (uri != null) {
            val mime = context.contentResolver.getType(uri) ?: "image/png"
            val bytes = context.contentResolver.openInputStream(uri)?.use { it.readBytes() }
            if (bytes != null && bytes.isNotEmpty()) {
                val ext = when {
                    mime.contains("jpeg") -> "jpg"
                    mime.contains("webp") -> "webp"
                    mime.contains("gif") -> "gif"
                    else -> "png"
                }
                onUploadImage(bytes, "attachment.$ext", mime)
            }
        }
    }

    val visibleTimeline = remember(state.snapshot.timeline) {
        state.snapshot.timeline.filter { evt ->
            evt.kind != "ThinkingDelta" || !evt.text.isNullOrBlank()
        }
    }

    LaunchedEffect(visibleTimeline.size, state.snapshot.isRunning) {
        if (visibleTimeline.isNotEmpty()) {
            listState.animateScrollToItem(visibleTimeline.lastIndex)
        }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(palette.canvas)
            .systemBarsPadding()
            .imePadding(),
    ) {
        // Top header bar (Remodex style)
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 14.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            CircularGlassButton(onClick = onOpenDrawer, size = 40.dp) {
                TwoLineMenuIcon(tint = palette.inkPrimary)
            }

            Spacer(Modifier.width(12.dp))

            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = state.activeSession?.title?.ifBlank { "New session" } ?: "Open Dev Hub",
                    color = palette.inkPrimary,
                    fontSize = 15.sp,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    text = state.activeWorkspace?.localPath ?: state.hostName,
                    color = palette.inkSecondary,
                    fontSize = 12.sp,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }

            Spacer(Modifier.width(8.dp))

            CircularGlassButton(
                onClick = { activePopover = ActivePopover.BRANCH },
                size = 38.dp,
            ) {
                Icon(
                    imageVector = Icons.Outlined.AccountTree,
                    contentDescription = "Git branch",
                    tint = palette.inkPrimary,
                    modifier = Modifier.size(18.dp),
                )
            }

            Spacer(Modifier.width(8.dp))

            CircularGlassButton(onClick = onRefresh, size = 38.dp) {
                Icon(
                    imageVector = Icons.Outlined.Refresh,
                    contentDescription = "Refresh",
                    tint = palette.inkPrimary,
                    modifier = Modifier.size(18.dp),
                )
            }
        }

        // Error banner if present
        if (!state.errorMessage.isNullOrBlank()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp, vertical = 4.dp)
                    .clip(RoundedCornerShape(12.dp))
                    .background(palette.warningBg)
                    .padding(horizontal = 12.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = state.errorMessage,
                    color = palette.warningInk,
                    fontSize = 12.sp,
                    modifier = Modifier.weight(1f),
                )
                Icon(
                    imageVector = Icons.Rounded.Close,
                    contentDescription = "Dismiss",
                    tint = palette.warningInk,
                    modifier = Modifier
                        .size(16.dp)
                        .clickable(onClick = onDismissError),
                )
            }
        }

        // Chat timeline
        Box(modifier = Modifier.weight(1f)) {
            if (visibleTimeline.isEmpty() && !state.snapshot.isRunning) {
                EmptyChatPlaceholder(
                    workspaceName = state.activeWorkspace?.name,
                    agentName = state.selectedAgent?.name,
                )
            } else {
                LazyColumn(
                    state = listState,
                    modifier = Modifier.fillMaxSize(),
                    contentPadding = PaddingValues(horizontal = 16.dp, vertical = 12.dp),
                    verticalArrangement = Arrangement.spacedBy(14.dp),
                ) {
                    itemsIndexed(visibleTimeline) { idx, evt ->
                        TimelineEventItem(
                            event = evt,
                            timestamp = if (idx == 0) TimeFormatters.shortClock(state.activeSession?.createdAt) else "",
                        )
                    }

                    state.snapshot.pendingApproval?.let { approval ->
                        item(key = "pending_approval") {
                            ApprovalCard(
                                approval = approval,
                                onApprove = { onResolveApproval(true) },
                                onDeny = { onResolveApproval(false) },
                            )
                        }
                    }

                    if (state.snapshot.isRunning) {
                        item(key = "live_status") {
                            Row(
                                modifier = Modifier
                                    .clip(RoundedCornerShape(14.dp))
                                    .background(palette.surfaceSubtle)
                                    .padding(horizontal = 12.dp, vertical = 8.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(14.dp),
                                    strokeWidth = 2.dp,
                                    color = palette.accent,
                                )
                                Text(
                                    text = state.snapshot.workingStatusLabel.ifBlank { "Working…" },
                                    color = palette.inkSecondary,
                                    fontSize = 13.sp,
                                )
                            }
                        }
                    }
                }
            }

            // Floating Glass Popovers anchored above the composer
            val selectedAgent = state.selectedAgent
            GlassPopoverMenu(
                expanded = activePopover == ActivePopover.MODEL,
                onDismiss = { activePopover = ActivePopover.NONE },
                sections = buildList {
                    if (state.agents.isNotEmpty()) {
                        add(
                            PopoverSection(
                                header = "Agent",
                                items = state.agents.map { agent ->
                                    PopoverOption(
                                        id = agent.handle,
                                        label = agent.name,
                                        subtitle = "@${agent.handle}",
                                        selected = agent.handle.equals(selectedAgent?.handle, ignoreCase = true),
                                    )
                                },
                            ),
                        )
                    }
                    val models = selectedAgent?.models.orEmpty()
                    if (models.isNotEmpty()) {
                        add(
                            PopoverSection(
                                header = "Model",
                                items = models.map { model ->
                                    PopoverOption(
                                        id = model,
                                        label = shortenModelName(model),
                                        selected = model.equals(state.selectedModel, ignoreCase = true),
                                    )
                                },
                            ),
                        )
                    }
                },
                onSelect = { header, option ->
                    if (header == "Agent") onSelectAgent(option.id) else onSelectModel(option.id)
                },
            )

            GlassPopoverMenu(
                expanded = activePopover == ActivePopover.REASONING,
                onDismiss = { activePopover = ActivePopover.NONE },
                sections = listOf(
                    PopoverSection(
                        header = "Reasoning",
                        items = (selectedAgent?.reasoningLevels ?: listOf("Low", "Medium", "High")).map { lvl ->
                            PopoverOption(
                                id = lvl,
                                label = lvl,
                                selected = lvl.equals(state.selectedReasoning, ignoreCase = true),
                            )
                        },
                    ),
                ),
                onSelect = { _, option -> onSelectReasoning(option.id) },
            )

            GlassPopoverMenu(
                expanded = activePopover == ActivePopover.MODE,
                onDismiss = { activePopover = ActivePopover.NONE },
                sections = listOf(
                    PopoverSection(
                        header = "Interaction Mode",
                        items = listOf(
                            PopoverOption("Chat", "Chat", "Direct edits & commands", state.interactionMode == "Chat"),
                            PopoverOption("Plan", "Plan", "Propose plan before changes", state.interactionMode == "Plan"),
                        ),
                    ),
                ),
                onSelect = { _, option -> onSelectMode(option.id) },
            )

            GlassPopoverMenu(
                expanded = activePopover == ActivePopover.PERMISSION,
                onDismiss = { activePopover = ActivePopover.NONE },
                sections = listOf(
                    PopoverSection(
                        header = "Tool Permissions",
                        items = listOf(
                            PopoverOption("AskOnWriteAndShell", "Ask on writes", "Prompt before edits or shell", state.permissionOverride == "AskOnWriteAndShell"),
                            PopoverOption("AutoApprove", "Auto-approve", "Run tools without prompting", state.permissionOverride == "AutoApprove"),
                            PopoverOption("ReadOnly", "Read-only", "Inspection tools only", state.permissionOverride == "ReadOnly"),
                        ),
                    ),
                ),
                onSelect = { _, option -> onSelectPermission(option.id) },
            )

            val branches = state.gitStatus?.branches.orEmpty()
            val currentBranch = state.gitStatus?.branch ?: state.activeWorkspace?.currentBranch
            GlassPopoverMenu(
                expanded = activePopover == ActivePopover.BRANCH,
                onDismiss = { activePopover = ActivePopover.NONE },
                sections = listOf(
                    PopoverSection(
                        header = "Git Branches",
                        items = if (branches.isEmpty()) {
                            listOf(PopoverOption(currentBranch ?: "main", currentBranch ?: "No git repo", selected = true))
                        } else {
                            branches.map { b ->
                                PopoverOption(b, b, selected = b == currentBranch)
                            }
                        },
                    ),
                ),
                onSelect = { _, option ->
                    if (branches.isNotEmpty() && option.id != currentBranch) {
                        onCheckoutBranch(option.id)
                    }
                },
            )
        }

        // Floating Rounded Composer Card (Remodex style)
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 14.dp)
                .padding(top = 6.dp, bottom = 10.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .shadow(
                        elevation = 6.dp,
                        shape = RoundedCornerShape(24.dp),
                        ambientColor = Color.Black.copy(alpha = 0.06f),
                        spotColor = Color.Black.copy(alpha = 0.06f),
                    )
                    .clip(RoundedCornerShape(24.dp))
                    .background(palette.glassSurface)
                    .border(1.dp, palette.glassBorder, RoundedCornerShape(24.dp))
                    .padding(horizontal = 14.dp, vertical = 12.dp),
            ) {
                // Attached images strip
                if (state.attachedImages.isNotEmpty()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState())
                            .padding(bottom = 8.dp),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        state.attachedImages.forEach { img ->
                            Row(
                                modifier = Modifier
                                    .clip(RoundedCornerShape(10.dp))
                                    .background(palette.surfaceSubtle)
                                    .padding(horizontal = 8.dp, vertical = 5.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.Image,
                                    contentDescription = null,
                                    tint = palette.inkSecondary,
                                    modifier = Modifier.size(14.dp),
                                )
                                Text(
                                    text = img.name,
                                    color = palette.inkPrimary,
                                    fontSize = 12.sp,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.widthIn(max = 120.dp),
                                )
                                Icon(
                                    imageVector = Icons.Rounded.Close,
                                    contentDescription = "Remove",
                                    tint = palette.inkSecondary,
                                    modifier = Modifier
                                        .size(14.dp)
                                        .clickable { onRemoveAttachedImage(img.path) },
                                )
                            }
                        }
                    }
                }

                // Multi-line prompt input
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 2.dp, vertical = 4.dp),
                ) {
                    if (state.draftPrompt.isEmpty()) {
                        Text(
                            text = "Ask anything... @agents, /commands",
                            color = palette.inkTertiary,
                            fontSize = 15.sp,
                        )
                    }
                    BasicTextField(
                        value = state.draftPrompt,
                        onValueChange = onDraftChange,
                        maxLines = 5,
                        textStyle = TextStyle(
                            color = palette.inkPrimary,
                            fontSize = 15.sp,
                            lineHeight = 21.sp,
                        ),
                        cursorBrush = SolidColor(palette.accent),
                        modifier = Modifier.fillMaxWidth(),
                    )
                }

                Spacer(Modifier.height(10.dp))

                // Composer inner action row: + | ⚡ Model ⌄ | ✦ Reasoning ⌄ | ↑/■
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    Box(
                        modifier = Modifier
                            .size(30.dp)
                            .clip(CircleShape)
                            .clickable {
                                imagePicker.launch(
                                    PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly),
                                )
                            },
                        contentAlignment = Alignment.Center,
                    ) {
                        if (state.isUploadingImage) {
                            CircularProgressIndicator(
                                modifier = Modifier.size(16.dp),
                                strokeWidth = 2.dp,
                                color = palette.accent,
                            )
                        } else {
                            Icon(
                                imageVector = Icons.Rounded.Add,
                                contentDescription = "Attach image",
                                tint = palette.inkSecondary,
                                modifier = Modifier.size(20.dp),
                            )
                        }
                    }

                    // Model / Agent selector chip
                    ComposerInlineChip(
                        icon = {
                            Icon(
                                imageVector = Icons.Outlined.Bolt,
                                contentDescription = null,
                                tint = palette.inkSecondary,
                                modifier = Modifier.size(14.dp),
                            )
                        },
                        label = shortenModelName(
                            state.selectedModel ?: state.selectedAgent?.name ?: "Agent",
                        ),
                        onClick = { activePopover = ActivePopover.MODEL },
                    )

                    // Reasoning selector chip
                    ComposerInlineChip(
                        icon = {
                            Icon(
                                imageVector = Icons.Outlined.AutoAwesome,
                                contentDescription = null,
                                tint = palette.inkSecondary,
                                modifier = Modifier.size(14.dp),
                            )
                        },
                        label = state.selectedReasoning,
                        onClick = { activePopover = ActivePopover.REASONING },
                    )

                    Spacer(Modifier.weight(1f))

                    val canSend = state.draftPrompt.isNotBlank() || state.attachedImages.isNotEmpty()
                    val isRunning = state.snapshot.isRunning
                    Box(
                        modifier = Modifier
                            .size(34.dp)
                            .clip(CircleShape)
                            .background(
                                if (isRunning || canSend) palette.sendButtonActive else palette.sendButtonIdle,
                            )
                            .clickable(enabled = isRunning || canSend) {
                                if (isRunning) onCancel() else onSend()
                            },
                        contentAlignment = Alignment.Center,
                    ) {
                        Icon(
                            imageVector = if (isRunning) Icons.Rounded.Stop else Icons.Rounded.ArrowUpward,
                            contentDescription = if (isRunning) "Stop" else "Send",
                            tint = if (isRunning || canSend) palette.sendButtonIconActive else palette.sendButtonIconIdle,
                            modifier = Modifier.size(18.dp),
                        )
                    }
                }
            }

            // Bottom metadata pills row (Local/Mode | Permission shield | Branch | Quota ring)
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                BottomGlassPill(
                    onClick = { activePopover = ActivePopover.MODE },
                ) {
                    Icon(
                        imageVector = Icons.Outlined.LaptopMac,
                        contentDescription = null,
                        tint = palette.inkSecondary,
                        modifier = Modifier.size(14.dp),
                    )
                    Spacer(Modifier.width(5.dp))
                    Text(
                        text = state.interactionMode,
                        color = palette.inkSecondary,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                    )
                    Icon(
                        imageVector = Icons.Rounded.KeyboardArrowDown,
                        contentDescription = null,
                        tint = palette.inkTertiary,
                        modifier = Modifier.size(15.dp),
                    )
                }

                BottomGlassPill(
                    onClick = { activePopover = ActivePopover.PERMISSION },
                ) {
                    Icon(
                        imageVector = Icons.Outlined.Shield,
                        contentDescription = "Permissions",
                        tint = if (state.permissionOverride == "AutoApprove") palette.diffAdd else palette.inkSecondary,
                        modifier = Modifier.size(14.dp),
                    )
                    Icon(
                        imageVector = Icons.Rounded.KeyboardArrowDown,
                        contentDescription = null,
                        tint = palette.inkTertiary,
                        modifier = Modifier.size(15.dp),
                    )
                }

                Spacer(Modifier.weight(1f))

                val branchLabel = state.gitStatus?.branch
                    ?: state.activeWorkspace?.currentBranch
                    ?: "Branch"
                BottomGlassPill(
                    onClick = { activePopover = ActivePopover.BRANCH },
                ) {
                    Icon(
                        imageVector = Icons.Outlined.AccountTree,
                        contentDescription = null,
                        tint = palette.inkSecondary,
                        modifier = Modifier.size(14.dp),
                    )
                    Spacer(Modifier.width(4.dp))
                    Text(
                        text = branchLabel,
                        color = palette.inkSecondary,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.widthIn(max = 110.dp),
                    )
                    Icon(
                        imageVector = Icons.Rounded.KeyboardArrowDown,
                        contentDescription = null,
                        tint = palette.inkTertiary,
                        modifier = Modifier.size(15.dp),
                    )
                }

                QuotaRingBadge(percentUsed = state.primaryQuotaPercent)
            }
        }
    }
}

@Composable
private fun EmptyChatPlaceholder(
    workspaceName: String?,
    agentName: String?,
) {
    val palette = LocalHubPalette.current
    Box(
        modifier = Modifier
            .fillMaxSize()
            .padding(32.dp),
        contentAlignment = Alignment.Center,
    ) {
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            HubBrandIcon(size = 44.dp)
            Spacer(Modifier.height(14.dp))
            Text(
                text = workspaceName?.let { "Ready in $it" } ?: "Start a conversation",
                color = palette.inkPrimary,
                fontSize = 17.sp,
                fontWeight = FontWeight.SemiBold,
            )
            Spacer(Modifier.height(6.dp))
            Text(
                text = agentName?.let { "Ask $it to inspect files, run commands, or edit code." }
                    ?: "Select a workspace or send a message below.",
                color = palette.inkSecondary,
                fontSize = 14.sp,
            )
        }
    }
}

@Composable
private fun TimelineEventItem(
    event: AgentEventDto,
    timestamp: String,
) {
    val palette = LocalHubPalette.current
    val isUser = event.agentHandle.equals("user", ignoreCase = true)

    when (event.kind) {
        "TextDelta" -> {
            val content = event.text.orEmpty().trim()
            if (content.isEmpty()) return

            if (isUser) {
                Column(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalAlignment = Alignment.End,
                ) {
                    Box(
                        modifier = Modifier
                            .widthIn(max = 310.dp)
                            .clip(RoundedCornerShape(20.dp))
                            .background(palette.userBubble)
                            .padding(horizontal = 16.dp, vertical = 12.dp),
                    ) {
                        Text(
                            text = content,
                            color = palette.inkPrimary,
                            fontSize = 15.sp,
                            lineHeight = 22.sp,
                        )
                    }
                    if (timestamp.isNotBlank()) {
                        Text(
                            text = timestamp,
                            color = palette.inkTertiary,
                            fontSize = 11.sp,
                            modifier = Modifier.padding(top = 4.dp, end = 4.dp),
                        )
                    }
                }
            } else {
                Column(
                    modifier = Modifier.fillMaxWidth(),
                    verticalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    MarkdownText(markdown = content, modifier = Modifier.fillMaxWidth())
                }
            }
        }

        "ToolCallStarted", "ToolCallCompleted" -> {
            var expanded by remember(event.toolCallId, event.toolName, event.toolInput) {
                mutableStateOf(false)
            }
            val completed = event.kind == "ToolCallCompleted"
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(14.dp))
                    .background(palette.surfaceElevated)
                    .border(1.dp, palette.glassBorder, RoundedCornerShape(14.dp))
                    .clickable { expanded = !expanded }
                    .padding(horizontal = 12.dp, vertical = 9.dp),
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    when {
                        !completed -> CircularProgressIndicator(
                            modifier = Modifier.size(14.dp),
                            strokeWidth = 1.8.dp,
                            color = palette.accent,
                        )

                        event.isError -> Icon(
                            imageVector = Icons.Outlined.ErrorOutline,
                            contentDescription = "Error",
                            tint = palette.diffRemove,
                            modifier = Modifier.size(16.dp),
                        )

                        else -> Icon(
                            imageVector = Icons.Outlined.CheckCircle,
                            contentDescription = "Done",
                            tint = palette.diffAdd,
                            modifier = Modifier.size(16.dp),
                        )
                    }

                    Icon(
                        imageVector = Icons.Outlined.Build,
                        contentDescription = null,
                        tint = palette.inkSecondary,
                        modifier = Modifier.size(14.dp),
                    )

                    Text(
                        text = event.toolName.orEmpty().ifBlank { "tool" },
                        color = palette.inkPrimary,
                        fontSize = 13.sp,
                        fontWeight = FontWeight.Medium,
                        fontFamily = FontFamily.Monospace,
                    )

                    if (!event.toolInput.isNullOrBlank()) {
                        Text(
                            text = event.toolInput.replace("\n", " "),
                            color = palette.inkSecondary,
                            fontSize = 12.sp,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f),
                        )
                    }
                }

                if (expanded && !event.text.isNullOrBlank()) {
                    Spacer(Modifier.height(8.dp))
                    Text(
                        text = event.text.take(1500),
                        color = palette.inkSecondary,
                        fontSize = 12.sp,
                        fontFamily = FontFamily.Monospace,
                        lineHeight = 17.sp,
                    )
                }
            }
        }

        "Error" -> {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(14.dp))
                    .background(palette.warningBg)
                    .padding(horizontal = 12.dp, vertical = 10.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Icon(
                    imageVector = Icons.Outlined.ErrorOutline,
                    contentDescription = null,
                    tint = palette.diffRemove,
                    modifier = Modifier.size(18.dp),
                )
                Text(
                    text = event.text.orEmpty(),
                    color = palette.inkPrimary,
                    fontSize = 13.sp,
                )
            }
        }
    }
}

@Composable
private fun ApprovalCard(
    approval: ToolApprovalRequestDto,
    onApprove: () -> Unit,
    onDeny: () -> Unit,
) {
    val palette = LocalHubPalette.current
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(18.dp))
            .background(palette.warningBg)
            .border(1.dp, palette.warningInk.copy(alpha = 0.25f), RoundedCornerShape(18.dp))
            .padding(14.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Text(
            text = "Approval required · @${approval.agentHandle}",
            color = palette.warningInk,
            fontSize = 12.sp,
            fontWeight = FontWeight.SemiBold,
        )
        Text(
            text = approval.toolName,
            color = palette.inkPrimary,
            fontSize = 14.sp,
            fontWeight = FontWeight.SemiBold,
            fontFamily = FontFamily.Monospace,
        )
        if (approval.summary.isNotBlank()) {
            Text(
                text = approval.summary,
                color = palette.inkSecondary,
                fontSize = 13.sp,
                lineHeight = 18.sp,
            )
        }
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Button(
                onClick = onApprove,
                shape = RoundedCornerShape(12.dp),
                colors = ButtonDefaults.buttonColors(
                    containerColor = palette.sendButtonActive,
                    contentColor = palette.sendButtonIconActive,
                ),
            ) {
                Text("Approve", fontSize = 13.sp, fontWeight = FontWeight.Medium)
            }
            OutlinedButton(
                onClick = onDeny,
                shape = RoundedCornerShape(12.dp),
            ) {
                Text("Deny", color = palette.inkPrimary, fontSize = 13.sp)
            }
        }
    }
}

@Composable
private fun ComposerInlineChip(
    icon: @Composable () -> Unit,
    label: String,
    onClick: () -> Unit,
) {
    val palette = LocalHubPalette.current
    Row(
        modifier = Modifier
            .clip(RoundedCornerShape(10.dp))
            .clickable(onClick = onClick)
            .padding(horizontal = 6.dp, vertical = 5.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        icon()
        Text(
            text = label,
            color = palette.inkSecondary,
            fontSize = 13.sp,
            fontWeight = FontWeight.Medium,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.widthIn(max = 108.dp),
        )
        Icon(
            imageVector = Icons.Rounded.KeyboardArrowDown,
            contentDescription = null,
            tint = palette.inkTertiary,
            modifier = Modifier.size(14.dp),
        )
    }
}

@Composable
private fun BottomGlassPill(
    onClick: () -> Unit,
    content: @Composable () -> Unit,
) {
    val palette = LocalHubPalette.current
    Row(
        modifier = Modifier
            .height(32.dp)
            .clip(RoundedCornerShape(16.dp))
            .background(palette.surfaceElevated)
            .border(1.dp, palette.glassBorder, RoundedCornerShape(16.dp))
            .clickable(onClick = onClick)
            .padding(horizontal = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        content()
    }
}

@Composable
private fun QuotaRingBadge(percentUsed: Int?) {
    val palette = LocalHubPalette.current
    val pct = percentUsed ?: 0
    Box(
        modifier = Modifier
            .size(32.dp)
            .clip(CircleShape)
            .background(palette.surfaceElevated)
            .border(1.dp, palette.glassBorder, CircleShape),
        contentAlignment = Alignment.Center,
    ) {
        Canvas(modifier = Modifier.size(22.dp)) {
            drawArc(
                color = palette.divider,
                startAngle = -90f,
                sweepAngle = 360f,
                useCenter = false,
                style = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round),
            )
            if (pct > 0) {
                drawArc(
                    color = if (pct > 85) palette.diffRemove else palette.inkSecondary,
                    startAngle = -90f,
                    sweepAngle = 360f * (pct / 100f),
                    useCenter = false,
                    style = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round),
                )
            }
        }
        Text(
            text = if (percentUsed != null) "$pct" else "–",
            color = palette.inkSecondary,
            fontSize = 9.sp,
            fontWeight = FontWeight.SemiBold,
        )
    }
}

private fun shortenModelName(raw: String): String {
    if (raw.startsWith("Default (", ignoreCase = true)) {
        return raw.substringAfter("(").substringBefore(" ").replaceFirstChar { it.uppercase() }
    }
    return raw
        .removePrefix("gemini-")
        .removePrefix("claude-")
        .take(18)
}
