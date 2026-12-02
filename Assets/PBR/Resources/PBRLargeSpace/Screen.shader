Shader "PBR/Large Space Screen"
{
    Properties
    {
        _FacePositiveX ("Reef +X", 2D) = "black" {}
        _FaceNegativeX ("Reef -X", 2D) = "black" {}
        _FacePositiveY ("Reef +Y", 2D) = "black" {}
        _FaceNegativeY ("Reef -Y", 2D) = "black" {}
        _FacePositiveZ ("Reef +Z", 2D) = "black" {}
        _FaceNegativeZ ("Reef -Z", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" }
        Pass
        {
            Cull Off
            ZWrite On

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_FacePositiveX); SAMPLER(sampler_FacePositiveX);
            TEXTURE2D(_FaceNegativeX); SAMPLER(sampler_FaceNegativeX);
            TEXTURE2D(_FacePositiveY); SAMPLER(sampler_FacePositiveY);
            TEXTURE2D(_FaceNegativeY); SAMPLER(sampler_FaceNegativeY);
            TEXTURE2D(_FacePositiveZ); SAMPLER(sampler_FacePositiveZ);
            TEXTURE2D(_FaceNegativeZ); SAMPLER(sampler_FaceNegativeZ);

            CBUFFER_START(UnityPerMaterial)
                float3 _PhysicalEye;
                float _CaptureTangent;
                float4 _AimA;
                float4 _AimB;
            CBUFFER_END

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
            };

            Varyings Vertex(float3 position : POSITION)
            {
                Varyings output;
                output.positionWS = TransformObjectToWorld(position);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                return output;
            }

            float2 FaceUV(float2 coordinates, float depth)
            {
                return coordinates / (depth * 2 * _CaptureTangent) + .5;
            }

            half3 Reef(float3 direction)
            {
                float3 d = direction;
                float3 a = abs(d);
                half3 color = 0;
                // The face axes match the capture cameras. Each face overscans the cube edges by one degree.
                if (a.x >= max(a.y, a.z))
                {
                    if (d.x >= 0) color = SAMPLE_TEXTURE2D_LOD(_FacePositiveX, sampler_FacePositiveX, FaceUV(float2(-d.z, d.y), a.x), 0).rgb;
                    else color = SAMPLE_TEXTURE2D_LOD(_FaceNegativeX, sampler_FaceNegativeX, FaceUV(float2(d.z, d.y), a.x), 0).rgb;
                }
                else if (a.y >= a.z)
                {
                    if (d.y >= 0) color = SAMPLE_TEXTURE2D_LOD(_FacePositiveY, sampler_FacePositiveY, FaceUV(float2(d.x, -d.z), a.y), 0).rgb;
                    else color = SAMPLE_TEXTURE2D_LOD(_FaceNegativeY, sampler_FaceNegativeY, FaceUV(float2(d.x, d.z), a.y), 0).rgb;
                }
                else if (d.z >= 0) color = SAMPLE_TEXTURE2D_LOD(_FacePositiveZ, sampler_FacePositiveZ, FaceUV(float2(d.x, d.y), a.z), 0).rgb;
                else color = SAMPLE_TEXTURE2D_LOD(_FaceNegativeZ, sampler_FaceNegativeZ, FaceUV(float2(-d.x, d.y), a.z), 0).rgb;
                return color;
            }

            float BoxDistance(float2 samplePosition, float2 halfSize)
            {
                float2 edge = abs(samplePosition) - halfSize;
                return max(edge.x, edge.y);
            }

            float LineDistance(float2 samplePosition, float2 start, float2 end)
            {
                float2 delta = end - start;
                float2 relativePosition = samplePosition - start;
                return length(relativePosition - delta * saturate(dot(relativePosition, delta) / dot(delta, delta)));
            }

            float LetterDistance(float2 offset, bool playerA)
            {
                if (playerA)
                {
                    float2 glyph = offset - float2(5.8, 2.8);
                    float legs = LineDistance(float2(abs(glyph.x), glyph.y), float2(1.05, -1.5), float2(0, 1.5));
                    float crossbar = LineDistance(glyph, float2(-.68, -.45), float2(.68, -.45));
                    return min(legs, crossbar) - .26;
                }

                float2 glyph = offset - float2(-7.0, 2.8);
                float stem = BoxDistance(glyph - float2(-.7, 0), float2(.25, 1.7));
                float2 bowlPoint = float2(glyph.x + .7, abs(glyph.y) - .73);
                float bowls = abs(length(bowlPoint * float2(1, 1.27)) - .96) - .25;
                return min(stem, max(bowls, -bowlPoint.x));
            }

            half3 DrawReticle(half3 color, float3 direction, float4 aim, bool playerA, float antialias)
            {
                if (aim.w == 0 || dot(direction, aim.xyz) < .995) return color;
                float3 right = normalize(cross(float3(0, 1, 0), aim.xyz));
                float2 offset = 100 * float2(dot(direction, right), dot(direction, cross(aim.xyz, right)));
                // A is shorter than B so both colors are visible when their aim directions coincide.
                float radius = playerA ? 3.6 : 5.8;
                float bars = min(BoxDistance(offset, float2(radius, .36)), BoxDistance(offset, float2(.36, radius)));
                bars = max(bars, -BoxDistance(offset, float2(.75, .75)));
                float shape = min(bars, LetterDistance(offset, playerA));

                half outline = 1 - smoothstep(.30 - antialias, .30 + antialias, shape);
                half fill = 1 - smoothstep(-antialias, antialias, shape);
                half3 tint = playerA ? half3(1, .28, .025) : half3(.015, .72, 1);
                return lerp(lerp(color, half3(.004, .008, .013), outline), tint, fill);
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                float3 direction = normalize(input.positionWS - _PhysicalEye);
                half3 color = Reef(direction);
                float antialias = clamp(50 * max(length(ddx(direction)), length(ddy(direction))), .03, .35);
                color = DrawReticle(color, direction, _AimB, false, antialias);
                color = DrawReticle(color, direction, _AimA, true, antialias);
                return half4(color, 1);
            }
            ENDHLSL
        }
    }
}
