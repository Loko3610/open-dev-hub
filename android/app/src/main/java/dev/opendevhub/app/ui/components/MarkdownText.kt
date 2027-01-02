package dev.opendevhub.app.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.opendevhub.app.ui.theme.HubPalette
import dev.opendevhub.app.ui.theme.LocalHubPalette

private sealed interface MarkdownBlock {
    data class Paragraph(val text: String) : MarkdownBlock
    data class Heading(val level: Int, val text: String) : MarkdownBlock
    data class CodeFence(val language: String, val code: String) : MarkdownBlock
    data class BulletItem(val text: String) : MarkdownBlock
}

/**
 * Clean, lightweight Markdown renderer tailored to the Remodex aesthetic:
 * crisp sans-serif paragraphs with subtle rounded monospace pills for inline `code`
 * and clean light-bordered code blocks.
 */
@Composable
fun MarkdownText(
    markdown: String,
    modifier: Modifier = Modifier,
) {
    val palette = LocalHubPalette.current
    val blocks = remember(markdown) { parseBlocks(markdown) }

    Column(
        modifier = modifier,
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        blocks.forEach { block ->
            when (block) {
                is MarkdownBlock.Heading -> {
                    val fontSize = when (block.level) {
                        1 -> 18.sp
                        2 -> 16.sp
                        else -> 15.sp
                    }
                    Text(
                        text = buildInlineAnnotatedString(block.text, palette),
                        color = palette.inkPrimary,
                        fontSize = fontSize,
                        fontWeight = FontWeight.SemiBold,
                        lineHeight = (fontSize.value + 6).sp,
                    )
                }

                is MarkdownBlock.Paragraph -> {
                    Text(
                        text = buildInlineAnnotatedString(block.text, palette),
                        color = palette.inkPrimary,
                        fontSize = 15.sp,
                        lineHeight = 23.sp,
                    )
                }

                is MarkdownBlock.BulletItem -> {
                    Text(
                        text = buildInlineAnnotatedString("•  ${block.text}", palette),
                        color = palette.inkPrimary,
                        fontSize = 15.sp,
                        lineHeight = 22.sp,
                        modifier = Modifier.padding(start = 6.dp),
                    )
                }

                is MarkdownBlock.CodeFence -> {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(14.dp))
                            .background(palette.surfaceSubtle)
                            .border(1.dp, palette.glassBorder, RoundedCornerShape(14.dp)),
                    ) {
                        if (block.language.isNotBlank()) {
                            Text(
                                text = block.language,
                                color = palette.inkSecondary,
                                fontSize = 11.sp,
                                fontWeight = FontWeight.Medium,
                                fontFamily = FontFamily.Monospace,
                                modifier = Modifier.padding(start = 12.dp, top = 8.dp, bottom = 2.dp),
                            )
                        }
                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState())
                                .padding(horizontal = 12.dp, vertical = 10.dp),
                        ) {
                            Text(
                                text = block.code,
                                color = palette.inlineCodeText,
                                fontSize = 13.sp,
                                lineHeight = 19.sp,
                                fontFamily = FontFamily.Monospace,
                            )
                        }
                    }
                }
            }
        }
    }
}

private fun parseBlocks(raw: String): List<MarkdownBlock> {
    val lines = raw.replace("\r\n", "\n").split("\n")
    val result = mutableListOf<MarkdownBlock>()
    val paragraphBuffer = mutableListOf<String>()
    var inFence = false
    var fenceLang = ""
    val fenceLines = mutableListOf<String>()

    fun flushParagraph() {
        if (paragraphBuffer.isNotEmpty()) {
            result.add(MarkdownBlock.Paragraph(paragraphBuffer.joinToString("\n").trim()))
            paragraphBuffer.clear()
        }
    }

    for (line in lines) {
        val trimmed = line.trim()
        if (trimmed.startsWith("```")) {
            if (!inFence) {
                flushParagraph()
                inFence = true
                fenceLang = trimmed.removePrefix("```").trim()
                fenceLines.clear()
            } else {
                result.add(MarkdownBlock.CodeFence(fenceLang, fenceLines.joinToString("\n")))
                inFence = false
                fenceLang = ""
                fenceLines.clear()
            }
            continue
        }

        if (inFence) {
            fenceLines.add(line)
            continue
        }

        if (trimmed.isEmpty()) {
            flushParagraph()
            continue
        }

        val headingMatch = Regex("^(#{1,3})\\s+(.+)$").find(trimmed)
        if (headingMatch != null) {
            flushParagraph()
            result.add(
                MarkdownBlock.Heading(
                    level = headingMatch.groupValues[1].length,
                    text = headingMatch.groupValues[2],
                ),
            )
            continue
        }

        if (trimmed.startsWith("- ") || trimmed.startsWith("* ")) {
            flushParagraph()
            result.add(MarkdownBlock.BulletItem(trimmed.drop(2).trim()))
            continue
        }

        paragraphBuffer.add(line)
    }

    if (inFence && fenceLines.isNotEmpty()) {
        result.add(MarkdownBlock.CodeFence(fenceLang, fenceLines.joinToString("\n")))
    }
    flushParagraph()
    return result
}

private fun buildInlineAnnotatedString(text: String, palette: HubPalette): AnnotatedString {
    return buildAnnotatedString {
        var i = 0
        while (i < text.length) {
            when {
                text[i] == '`' -> {
                    val end = text.indexOf('`', i + 1)
                    if (end > i + 1) {
                        val code = text.substring(i + 1, end)
                        pushStyle(
                            SpanStyle(
                                fontFamily = FontFamily.Monospace,
                                fontSize = 13.5.sp,
                                background = palette.inlineCodeBg,
                                color = palette.inlineCodeText,
                            ),
                        )
                        append(" $code ")
                        pop()
                        i = end + 1
                    } else {
                        append('`')
                        i++
                    }
                }

                text.startsWith("**", i) -> {
                    val end = text.indexOf("**", i + 2)
                    if (end > i + 2) {
                        pushStyle(SpanStyle(fontWeight = FontWeight.SemiBold))
                        append(text.substring(i + 2, end))
                        pop()
                        i = end + 2
                    } else {
                        append("**")
                        i += 2
                    }
                }

                text[i] == '*' && (i + 1 < text.length && text[i + 1] != ' ') -> {
                    val end = text.indexOf('*', i + 1)
                    if (end > i + 1) {
                        pushStyle(SpanStyle(fontStyle = FontStyle.Italic))
                        append(text.substring(i + 1, end))
                        pop()
                        i = end + 1
                    } else {
                        append('*')
                        i++
                    }
                }

                else -> {
                    append(text[i])
                    i++
                }
            }
        }
    }
}
