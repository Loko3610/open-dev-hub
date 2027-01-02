package dev.opendevhub.app.ui.screens

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.outlined.Lock
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.opendevhub.app.ui.HubUiState
import dev.opendevhub.app.ui.components.CircularGlassButton
import dev.opendevhub.app.ui.theme.LocalHubPalette
import dev.opendevhub.app.ui.theme.ThemePreference

@Composable
fun SettingsScreen(
    state: HubUiState,
    onBack: () -> Unit,
    onSelectTheme: (ThemePreference) -> Unit,
    onLogout: () -> Unit,
) {
    val palette = LocalHubPalette.current

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(palette.canvas)
            .systemBarsPadding()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 18.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(18.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            CircularGlassButton(onClick = onBack, size = 40.dp) {
                Icon(
                    imageVector = Icons.AutoMirrored.Rounded.ArrowBack,
                    contentDescription = "Back",
                    tint = palette.inkPrimary,
                    modifier = Modifier.size(20.dp),
                )
            }
            Spacer(Modifier.width(12.dp))
            Text(
                text = "Settings",
                color = palette.inkPrimary,
                fontSize = 20.sp,
                fontWeight = FontWeight.SemiBold,
            )
        }

        // Connection Card
        SettingsCard(title = "Connection") {
            SettingsKeyValue("Host", state.hostName.ifBlank { "—" }, mono = true)
            HorizontalDivider(color = palette.divider)
            SettingsKeyValue("Server URL", state.serverUrl.ifBlank { "—" }, mono = true)
            HorizontalDivider(color = palette.divider)
            SettingsKeyValue("Workspaces", "${state.workspaces.size}")
            HorizontalDivider(color = palette.divider)
            SettingsKeyValue("Enabled Agents", "${state.agents.size}")
        }

        // Theme Card
        SettingsCard(title = "Appearance") {
            listOf(
                ThemePreference.LIGHT to "Light (Remodex style)",
                ThemePreference.DARK to "Dark (Obsidian)",
                ThemePreference.SYSTEM to "Follow system",
            ).forEachIndexed { idx, (pref, label) ->
                if (idx > 0) HorizontalDivider(color = palette.divider)
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable { onSelectTheme(pref) }
                        .padding(vertical = 12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        text = label,
                        color = palette.inkPrimary,
                        fontSize = 15.sp,
                        modifier = Modifier.weight(1f),
                    )
                    if (state.themePreference == pref) {
                        Icon(
                            imageVector = Icons.Rounded.Check,
                            contentDescription = "Selected",
                            tint = palette.accent,
                            modifier = Modifier.size(18.dp),
                        )
                    }
                }
            }
        }

        // Usage Card
        if (state.usage.isNotEmpty()) {
            SettingsCard(title = "Provider Usage") {
                state.usage.forEachIndexed { idx, u ->
                    if (idx > 0) HorizontalDivider(color = palette.divider)
                    val value = when {
                        u.quotaPercentUsed != null -> "${u.quotaPercentUsed.toInt()}% quota"
                        u.estimatedCostUsd > 0 -> String.format("$%.2f", u.estimatedCostUsd)
                        else -> "${u.requestCount} requests"
                    }
                    SettingsKeyValue(u.providerKey, value, mono = true)
                }
            }
        }

        Spacer(Modifier.height(4.dp))

        Button(
            onClick = onLogout,
            shape = RoundedCornerShape(14.dp),
            colors = ButtonDefaults.buttonColors(
                containerColor = palette.diffRemove,
                contentColor = palette.canvas,
            ),
            modifier = Modifier
                .fillMaxWidth()
                .height(48.dp),
        ) {
            Icon(
                imageVector = Icons.Outlined.Lock,
                contentDescription = null,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(8.dp))
            Text("Lock Vault & Sign Out", fontWeight = FontWeight.Medium)
        }
    }
}

@Composable
private fun SettingsCard(
    title: String,
    content: @Composable () -> Unit,
) {
    val palette = LocalHubPalette.current
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(
            text = title,
            color = palette.inkSecondary,
            fontSize = 12.sp,
            fontWeight = FontWeight.SemiBold,
            modifier = Modifier.padding(horizontal = 4.dp),
        )
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(18.dp))
                .background(palette.surfaceElevated)
                .border(1.dp, palette.glassBorder, RoundedCornerShape(18.dp))
                .padding(horizontal = 16.dp, vertical = 6.dp),
        ) {
            content()
        }
    }
}

@Composable
private fun SettingsKeyValue(label: String, value: String, mono: Boolean = false) {
    val palette = LocalHubPalette.current
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 12.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = label,
            color = palette.inkSecondary,
            fontSize = 14.sp,
            modifier = Modifier.weight(1f),
        )
        Text(
            text = value,
            color = palette.inkPrimary,
            fontSize = 14.sp,
            fontFamily = if (mono) FontFamily.Monospace else FontFamily.SansSerif,
            fontWeight = FontWeight.Medium,
        )
    }
}
