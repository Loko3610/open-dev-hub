package dev.opendevhub.app.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.Terminal
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Popup
import androidx.compose.ui.window.PopupProperties
import dev.opendevhub.app.ui.theme.LocalHubPalette

@Composable
fun HubBrandIcon(size: Dp = 30.dp) {
    Box(
        modifier = Modifier
            .size(size)
            .clip(RoundedCornerShape(size * 0.28f))
            .background(
                Brush.linearGradient(
                    colors = listOf(Color(0xFF6B76FF), Color(0xFF4F59E8)),
                ),
            ),
        contentAlignment = Alignment.Center,
    ) {
        Icon(
            imageVector = Icons.Rounded.Terminal,
            contentDescription = "Open Dev Hub",
            tint = Color.White,
            modifier = Modifier.size(size * 0.58f),
        )
    }
}

@Composable
fun CircularGlassButton(
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    size: Dp = 40.dp,
    content: @Composable () -> Unit,
) {
    val palette = LocalHubPalette.current
    Box(
        modifier = modifier
            .size(size)
            .shadow(elevation = 4.dp, shape = CircleShape, ambientColor = Color.Black.copy(alpha = 0.08f), spotColor = Color.Black.copy(alpha = 0.08f))
            .clip(CircleShape)
            .background(palette.glassSurface)
            .border(1.dp, palette.glassBorder, CircleShape)
            .clickable(onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        content()
    }
}

@Composable
fun TwoLineMenuIcon(tint: Color, modifier: Modifier = Modifier) {
    Column(
        modifier = modifier,
        verticalArrangement = Arrangement.spacedBy(4.dp),
        horizontalAlignment = Alignment.Start,
    ) {
        Box(
            modifier = Modifier
                .size(width = 16.dp, height = 1.8.dp)
                .clip(RoundedCornerShape(1.dp))
                .background(tint),
        )
        Box(
            modifier = Modifier
                .size(width = 11.dp, height = 1.8.dp)
                .clip(RoundedCornerShape(1.dp))
                .background(tint),
        )
    }
}

data class PopoverSection(
    val header: String,
    val items: List<PopoverOption>,
)

data class PopoverOption(
    val id: String,
    val label: String,
    val subtitle: String? = null,
    val selected: Boolean = false,
)

/**
 * Floating frosted glass popover menu matching the Remodex Speed/Reasoning menu aesthetic.
 */
@Composable
fun GlassPopoverMenu(
    expanded: Boolean,
    onDismiss: () -> Unit,
    sections: List<PopoverSection>,
    onSelect: (sectionHeader: String, option: PopoverOption) -> Unit,
    alignment: Alignment = Alignment.BottomCenter,
) {
    if (!expanded) return
    val palette = LocalHubPalette.current

    Popup(
        alignment = alignment,
        onDismissRequest = onDismiss,
        properties = PopupProperties(focusable = true),
    ) {
        Surface(
            modifier = Modifier
                .padding(horizontal = 16.dp, vertical = 8.dp)
                .widthIn(min = 210.dp, max = 280.dp)
                .shadow(
                    elevation = 18.dp,
                    shape = RoundedCornerShape(22.dp),
                    ambientColor = Color.Black.copy(alpha = 0.14f),
                    spotColor = Color.Black.copy(alpha = 0.14f),
                )
                .border(1.dp, palette.glassBorder, RoundedCornerShape(22.dp)),
            shape = RoundedCornerShape(22.dp),
            color = palette.glassSurface,
        ) {
            Column(
                modifier = Modifier
                    .verticalScroll(rememberScrollState())
                    .padding(vertical = 10.dp),
            ) {
                sections.forEachIndexed { sIdx, section ->
                    if (sIdx > 0) {
                        HorizontalDivider(
                            modifier = Modifier.padding(vertical = 8.dp, horizontal = 14.dp),
                            color = palette.divider,
                        )
                    }
                    Text(
                        text = section.header,
                        color = palette.inkSecondary,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                        modifier = Modifier.padding(horizontal = 18.dp, vertical = 4.dp),
                    )
                    section.items.forEach { option ->
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clickable {
                                    onSelect(section.header, option)
                                    onDismiss()
                                }
                                .padding(horizontal = 14.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                modifier = Modifier.width(24.dp),
                                contentAlignment = Alignment.Center,
                            ) {
                                if (option.selected) {
                                    Icon(
                                        imageVector = Icons.Rounded.Check,
                                        contentDescription = "Selected",
                                        tint = palette.inkPrimary,
                                        modifier = Modifier.size(16.dp),
                                    )
                                }
                            }
                            Spacer(Modifier.width(4.dp))
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = option.label,
                                    color = palette.inkPrimary,
                                    fontSize = 15.sp,
                                    fontWeight = if (option.selected) FontWeight.Medium else FontWeight.Normal,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                if (!option.subtitle.isNullOrBlank()) {
                                    Text(
                                        text = option.subtitle,
                                        color = palette.inkSecondary,
                                        fontSize = 12.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
