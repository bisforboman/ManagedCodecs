#!/usr/bin/env python3
"""Writes src/ManagedCodecs.Opus/SilkTables.cs from RFC 6716's Appendix A source (its silk/ tables, which RFC 6716 4.2
also prints in its prose): the entropy coder's iCDFs, the NLSF and LTP codebooks, the pitch contours, the cosine table
and the reference resampler's coefficients.

Usage: tools/opus-silk-tables.py <the extracted opus-rfc6716 directory>
(tools/make-opus-rfc-samples.sh shows how to extract it: Appendix A.1's one-liner.)
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(sys.argv[1]) / "silk"
OUT = pathlib.Path(__file__).resolve().parent.parent / "src" / "ManagedCodecs.Opus" / "SilkTables.cs"
SOURCES = ["tables_other.c", "tables_gain.c", "tables_LTP.c", "tables_NLSF_CB_NB_MB.c", "tables_NLSF_CB_WB.c",
           "tables_pitch_lag.c", "tables_pulses_per_block.c", "pitch_est_tables.c", "table_LSF_cos.c", "resampler_rom.c"]
MACROS = {"OFFSET_VL_Q10": 32, "OFFSET_VH_Q10": 100, "OFFSET_UVL_Q10": 100, "OFFSET_UVH_Q10": 240}

text = ""
for name in SOURCES:
    source = (ROOT / name).read_text(encoding="utf-8")
    text += re.sub(r"/\*.*?\*/", "", source, flags=re.S)


def values(name):
    match = re.search(r"\b" + re.escape(name) + r"\s*(\[[^=]*\])?\s*=\s*\{(.*?)\};", text, re.S)
    if match is None:
        raise SystemExit(f"{name} not found")
    body = match.group(2).replace("{", " ").replace("}", " ")
    result = []
    for item in body.split(","):
        item = item.strip()
        if not item:
            continue
        for macro, value in MACROS.items():
            item = item.replace(macro, str(value))
        if not re.fullmatch(r"[-+ 0-9]+", item):
            raise SystemExit(f"{name}: unexpected element {item!r}")
        result.append(eval(item))  # only digits, spaces, + and -: checked above
    return result


# (C# name, C name, C# element type, expected length)
TABLES = [
    ("TypeOffsetVad", "silk_type_offset_VAD_iCDF", "byte", 4),
    ("TypeOffsetNoVad", "silk_type_offset_no_VAD_iCDF", "byte", 2),
    ("Gain", "silk_gain_iCDF", "byte", 24),
    ("DeltaGain", "silk_delta_gain_iCDF", "byte", 41),
    ("Uniform3", "silk_uniform3_iCDF", "byte", 3),
    ("Uniform4", "silk_uniform4_iCDF", "byte", 4),
    ("Uniform5", "silk_uniform5_iCDF", "byte", 5),
    ("Uniform6", "silk_uniform6_iCDF", "byte", 6),
    ("Uniform8", "silk_uniform8_iCDF", "byte", 8),
    ("NlsfExt", "silk_NLSF_EXT_iCDF", "byte", 7),
    ("NlsfInterpolationFactor", "silk_NLSF_interpolation_factor_iCDF", "byte", 5),
    ("NlsfCb1NbMbQ8", "silk_NLSF_CB1_NB_MB_Q8", "byte", 320),
    ("NlsfCb1IcdfNbMb", "silk_NLSF_CB1_iCDF_NB_MB", "byte", 64),
    ("NlsfCb2SelectNbMb", "silk_NLSF_CB2_SELECT_NB_MB", "byte", 160),
    ("NlsfCb2IcdfNbMb", "silk_NLSF_CB2_iCDF_NB_MB", "byte", 72),
    ("NlsfPredNbMbQ8", "silk_NLSF_PRED_NB_MB_Q8", "byte", 18),
    ("NlsfDeltaMinNbMbQ15", "silk_NLSF_DELTA_MIN_NB_MB_Q15", "short", 11),
    ("NlsfCb1WbQ8", "silk_NLSF_CB1_WB_Q8", "byte", 512),
    ("NlsfCb1IcdfWb", "silk_NLSF_CB1_iCDF_WB", "byte", 64),
    ("NlsfCb2SelectWb", "silk_NLSF_CB2_SELECT_WB", "byte", 256),
    ("NlsfCb2IcdfWb", "silk_NLSF_CB2_iCDF_WB", "byte", 72),
    ("NlsfPredWbQ8", "silk_NLSF_PRED_WB_Q8", "byte", 30),
    ("NlsfDeltaMinWbQ15", "silk_NLSF_DELTA_MIN_WB_Q15", "short", 17),
    ("PitchLag", "silk_pitch_lag_iCDF", "byte", 32),
    ("PitchDelta", "silk_pitch_delta_iCDF", "byte", 21),
    ("PitchContour", "silk_pitch_contour_iCDF", "byte", 34),
    ("PitchContourNb", "silk_pitch_contour_NB_iCDF", "byte", 11),
    ("PitchContour10Ms", "silk_pitch_contour_10_ms_iCDF", "byte", 12),
    ("PitchContour10MsNb", "silk_pitch_contour_10_ms_NB_iCDF", "byte", 3),
    ("CbLagsStage2", "silk_CB_lags_stage2", "sbyte", 44),
    ("CbLagsStage2_10Ms", "silk_CB_lags_stage2_10_ms", "sbyte", 6),
    ("CbLagsStage3", "silk_CB_lags_stage3", "sbyte", 136),
    ("CbLagsStage3_10Ms", "silk_CB_lags_stage3_10_ms", "sbyte", 24),
    ("LtpPerIndex", "silk_LTP_per_index_iCDF", "byte", 3),
    ("LtpGain0", "silk_LTP_gain_iCDF_0", "byte", 8),
    ("LtpGain1", "silk_LTP_gain_iCDF_1", "byte", 16),
    ("LtpGain2", "silk_LTP_gain_iCDF_2", "byte", 32),
    ("LtpGainVq0", "silk_LTP_gain_vq_0", "sbyte", 40),
    ("LtpGainVq1", "silk_LTP_gain_vq_1", "sbyte", 80),
    ("LtpGainVq2", "silk_LTP_gain_vq_2", "sbyte", 160),
    ("LtpScale", "silk_LTPscale_iCDF", "byte", 3),
    ("LtpScalesQ14", "silk_LTPScales_table_Q14", "short", 3),
    ("RateLevels", "silk_rate_levels_iCDF", "byte", 18),
    ("PulsesPerBlock", "silk_pulses_per_block_iCDF", "byte", 180),
    ("ShellCodeTable0", "silk_shell_code_table0", "byte", 152),
    ("ShellCodeTable1", "silk_shell_code_table1", "byte", 152),
    ("ShellCodeTable2", "silk_shell_code_table2", "byte", 152),
    ("ShellCodeTable3", "silk_shell_code_table3", "byte", 152),
    ("ShellCodeTableOffsets", "silk_shell_code_table_offsets", "byte", 17),
    ("Lsb", "silk_lsb_iCDF", "byte", 2),
    ("Sign", "silk_sign_iCDF", "byte", 42),
    ("LbrrFlags2", "silk_LBRR_flags_2_iCDF", "byte", 3),
    ("LbrrFlags3", "silk_LBRR_flags_3_iCDF", "byte", 7),
    ("StereoPredJoint", "silk_stereo_pred_joint_iCDF", "byte", 25),
    ("StereoPredQuantQ13", "silk_stereo_pred_quant_Q13", "short", 16),
    ("StereoOnlyCodeMid", "silk_stereo_only_code_mid_iCDF", "byte", 2),
    ("QuantizationOffsetsQ10", "silk_Quantization_Offsets_Q10", "short", 4),
    ("LsfCosQ12", "silk_LSFCosTab_FIX_Q12", "short", 129),
    ("ResamplerUp2Hq0", "silk_resampler_up2_hq_0", "short", 3),
    ("ResamplerUp2Hq1", "silk_resampler_up2_hq_1", "short", 3),
    ("ResamplerFracFir12", "silk_resampler_frac_FIR_12", "short", 48),
]

lines = [
    "// <auto-generated>",
    "// Written by tools/opus-silk-tables.py from RFC 6716's Appendix A source (silk/tables_*.c, pitch_est_tables.c,",
    "// table_LSF_cos.c, resampler_rom.c). Do not edit by hand.",
    "// </auto-generated>",
    "",
    "namespace ManagedCodecs.Opus;",
    "",
    "/// <summary>SILK's tables (RFC 6716 4.2), as its Appendix A code gives them; 2-D ones row after row.</summary>",
    "internal static class SilkTables",
    "{",
]
for cs, c, kind, length in TABLES:
    data = values(c)
    if len(data) != length:
        raise SystemExit(f"{c}: {len(data)} values, expected {length}")
    lines.append(f"    /// <summary>{c}.</summary>")
    lines.append(f"    public static ReadOnlySpan<{kind}> {cs} =>")
    lines.append("    [")
    for i in range(0, length, 16):
        lines.append("        " + " ".join(f"{v}," for v in data[i:i + 16]))
    lines.append("    ];")
    lines.append("")
lines[-1] = "}"
OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
print(f"wrote {OUT}")
