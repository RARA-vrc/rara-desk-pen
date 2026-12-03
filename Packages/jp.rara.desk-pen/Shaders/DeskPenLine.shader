// RARA Desk Pen - line shader.
// Every quad of a DeskPenLedger mesh is one piece of a line, from point A (POSITION) to point B (TEXCOORD0.xyz) with
// half width TEXCOORD0.w, in the set's space. The vertex shader lays a quad facing this eye over the piece's outline;
// the pixel shader casts the eye ray and keeps what lies within the half width of the segment A-B, so every piece is
// an exact round-ended capsule. Pieces of one line overlap at their ends, which gives round joints with no seams.
// Opaque with depth (SV_Depth = the capsule's surface; remapped to 0..1 on OpenGL ES), edges smoothed by alpha to
// coverage (MSAA). Unity fog applies. A second, depth-only pass puts the lines in the camera depth texture (depth-based fog).
// Far lines thinner than _MinPixels stay that wide on screen and fade instead of breaking up.
Shader "RARA/DeskPen/Line"
{
    Properties
    {
        _Shade ("Roundness Shading", Range(0, 1)) = 0.18
        _MinPixels ("Minimum Width (pixels)", Range(0, 3)) = 1.2
        _Brightness ("Brightness", Range(0.2, 2)) = 1
        _GlowBoost ("Glow at Full (extra brightness)", Range(0, 10)) = 4
    }
    SubShader
    {
        Tags { "Queue" = "Geometry+10" "RenderType" = "Opaque" "IgnoreProjector" = "True" "DisableBatching" = "True" }
        Pass
        {
            Tags { "LightMode" = "ForwardBase" }
            Cull Off
            ZWrite On
            AlphaToMask On

            CGPROGRAM
            // 3.5 (SV_VertexID, nointerpolation): also OpenGL ES 3.0 phones; nothing here needs more
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fog
            #include "UnityCG.cginc"

            float _Shade;
            float _MinPixels;
            float _Brightness;
            float _GlowBoost;

            struct appdata
            {
                float4 vertex : POSITION;   // A
                float4 uv0 : TEXCOORD0;     // B, half width
                fixed4 color : COLOR;
                uint vid : SV_VertexID;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 wpos : TEXCOORD0;
                nointerpolation float3 a : TEXCOORD1;
                nointerpolation float3 b : TEXCOORD2;
                nointerpolation float hw : TEXCOORD3;
                nointerpolation half3 col : TEXCOORD4;
                nointerpolation half glow : TEXCOORD5;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // world size of one pixel at this distance from the eye
            float pixelSize(float dist)
            {
                return dist * 2.0 / max(abs(UNITY_MATRIX_P[1][1]) * _ScreenParams.y, 1.0);
            }

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 a = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1)).xyz;
                float3 b = mul(unity_ObjectToWorld, float4(v.uv0.xyz, 1)).xyz;
                float hw = v.uv0.w;
                o.a = a;
                o.b = b;
                o.hw = hw;
                fixed3 c = v.color.rgb;
                #if !defined(UNITY_COLORSPACE_GAMMA)
                c = GammaToLinearSpace(c);
                #endif
                // glow (vertex alpha, 0..1): emission above 1, which bloom picks up; a glowing line is shaded less
                half g = v.color.a;
                o.glow = g;
                o.col = c * _Brightness * (1 + g * _GlowBoost);
                if (hw <= 0)
                {
                    // an empty slot: all four corners on one point, no area
                    o.wpos = a;
                    o.pos = float4(0, 0, 0, 1);
                    return o;
                }
                float3 eye = _WorldSpaceCameraPos;
                float3 mid = (a + b) * 0.5;
                float3 view = mid - eye;
                float dm = max(length(view), 1e-4);
                view /= dm;
                // central projection of both ends onto the plane through mid square to the view
                float da = max(dot(a - eye, view), 0.01);
                float db = max(dot(b - eye, view), 0.01);
                float3 pa = eye + (a - eye) * (dm / da);
                float3 pb = eye + (b - eye) * (dm / db);
                float3 axis = pb - pa;
                float len = length(axis);
                float3 right;
                if (len > 1e-7) right = axis / len;
                else
                {
                    float3 up = abs(view.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0);
                    right = normalize(cross(view, up));
                }
                float3 side = normalize(cross(view, right));
                float px = pixelSize(dm);
                float r = max(hw, px * _MinPixels * 0.5) * (dm / min(da, db)) + px * 1.5;
                uint corner = v.vid & 3;
                float3 w = ((corner & 1) ? pb + right * r : pa - right * r) + side * ((corner & 2) ? r : -r);
                o.wpos = w;
                o.pos = mul(UNITY_MATRIX_VP, float4(w, 1));
                return o;
            }

            half4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 eye = _WorldSpaceCameraPos;
                float3 d = normalize(i.wpos - eye);
                // closest points of the eye ray (eye + d t) and the segment a + u s, s in 0..1
                float3 u = i.b - i.a;
                float3 w0 = eye - i.a;
                float uu = dot(u, u);
                float ud = dot(u, d);
                float uw = dot(u, w0);
                float dw = dot(d, w0);
                float den = uu - ud * ud;
                float s = den > 1e-12 ? saturate((uw - ud * dw) / den) : 0;
                float3 q = i.a + u * s;
                float t = max(dot(q - eye, d), 0);
                float dist = length(eye + d * t - q);
                float px = pixelSize(t);
                float rEff = max(i.hw, px * _MinPixels * 0.5);
                float cover = saturate((rEff - dist) / px + 0.5);
                // lines thinner than the minimum fade with their true width
                cover *= saturate(i.hw / rEff * 1.5);
                clip(cover - 0.004);
                // depth: where the ray meets the capsule's surface (front side)
                float h = sqrt(saturate(1 - (dist * dist) / (rEff * rEff)));
                float th = max(t - h * rEff, 0.001);
                float4 cp = mul(UNITY_MATRIX_VP, float4(eye + d * th, 1));
                depth = cp.z / cp.w;
                #if !defined(UNITY_REVERSED_Z)
                // OpenGL / OpenGL ES (Quest, Android): clip z runs -1..1 but the depth written runs 0..1
                // (2026-12-03: without this every line would count as nearer than it is)
                depth = depth * 0.5 + 0.5;
                #endif
                float shade = lerp(lerp(1 - _Shade, 1, h), 1, i.glow);
                half4 col = half4(i.col * shade, cover);
                // Unity's own fog (Lighting settings), from the capsule's surface (v1.0.5, 2026-12-03). Written out instead of
                // UNITY_APPLY_FOG: on mobile that macro expects a factor made in the vertex shader, here it is per pixel.
                #if defined(FOG_LINEAR) || defined(FOG_EXP) || defined(FOG_EXP2)
                UNITY_CALC_FOG_FACTOR(cp.z);
                col.rgb = lerp(unity_FogColor.rgb, col.rgb, saturate(unityFogFactor));
                #endif
                return col;
            }
            ENDCG
        }
        // Depth only (v1.0.4, 2026-12-03): Unity draws the camera depth texture (_CameraDepthTexture) with the ShadowCaster
        // pass, also for renderers with Cast Shadows Off. Without it the lines were missing there, so depth-based fog
        // (e.g. VRCLV froxel fog) used the depth of whatever lay behind a line and the line looked faint / dashed.
        // The capsule test is the eye's, so it is skipped in an orthographic (directional) shadow map; keep the line
        // renderers' Cast Shadows Off (the builder does).
        Pass
        {
            Tags { "LightMode" = "ShadowCaster" }
            Cull Off
            ZWrite On
            ColorMask 0

            CGPROGRAM
            // 3.5 (SV_VertexID, nointerpolation): also OpenGL ES 3.0 phones; nothing here needs more
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            float _Shade;
            float _MinPixels;
            float _Brightness;
            float _GlowBoost;

            struct appdata
            {
                float4 vertex : POSITION;   // A
                float4 uv0 : TEXCOORD0;     // B, half width
                fixed4 color : COLOR;
                uint vid : SV_VertexID;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 wpos : TEXCOORD0;
                nointerpolation float3 a : TEXCOORD1;
                nointerpolation float3 b : TEXCOORD2;
                nointerpolation float hw : TEXCOORD3;
                nointerpolation half3 col : TEXCOORD4;
                nointerpolation half glow : TEXCOORD5;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // world size of one pixel at this distance from the eye
            float pixelSize(float dist)
            {
                return dist * 2.0 / max(abs(UNITY_MATRIX_P[1][1]) * _ScreenParams.y, 1.0);
            }

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 a = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1)).xyz;
                float3 b = mul(unity_ObjectToWorld, float4(v.uv0.xyz, 1)).xyz;
                float hw = v.uv0.w;
                o.a = a;
                o.b = b;
                o.hw = hw;
                fixed3 c = v.color.rgb;
                #if !defined(UNITY_COLORSPACE_GAMMA)
                c = GammaToLinearSpace(c);
                #endif
                // glow (vertex alpha, 0..1): emission above 1, which bloom picks up; a glowing line is shaded less
                half g = v.color.a;
                o.glow = g;
                o.col = c * _Brightness * (1 + g * _GlowBoost);
                if (hw <= 0)
                {
                    // an empty slot: all four corners on one point, no area
                    o.wpos = a;
                    o.pos = float4(0, 0, 0, 1);
                    return o;
                }
                float3 eye = _WorldSpaceCameraPos;
                float3 mid = (a + b) * 0.5;
                float3 view = mid - eye;
                float dm = max(length(view), 1e-4);
                view /= dm;
                // central projection of both ends onto the plane through mid square to the view
                float da = max(dot(a - eye, view), 0.01);
                float db = max(dot(b - eye, view), 0.01);
                float3 pa = eye + (a - eye) * (dm / da);
                float3 pb = eye + (b - eye) * (dm / db);
                float3 axis = pb - pa;
                float len = length(axis);
                float3 right;
                if (len > 1e-7) right = axis / len;
                else
                {
                    float3 up = abs(view.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0);
                    right = normalize(cross(view, up));
                }
                float3 side = normalize(cross(view, right));
                float px = pixelSize(dm);
                float r = max(hw, px * _MinPixels * 0.5) * (dm / min(da, db)) + px * 1.5;
                uint corner = v.vid & 3;
                float3 w = ((corner & 1) ? pb + right * r : pa - right * r) + side * ((corner & 2) ? r : -r);
                o.wpos = w;
                o.pos = mul(UNITY_MATRIX_VP, float4(w, 1));
                return o;
            }

            half4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                if (UNITY_MATRIX_P[3][3] > 0.5) discard;           // a directional light's shadow map: the ray math is the camera's
                float3 eye = _WorldSpaceCameraPos;
                float3 d = normalize(i.wpos - eye);
                // closest points of the eye ray (eye + d t) and the segment a + u s, s in 0..1
                float3 u = i.b - i.a;
                float3 w0 = eye - i.a;
                float uu = dot(u, u);
                float ud = dot(u, d);
                float uw = dot(u, w0);
                float dw = dot(d, w0);
                float den = uu - ud * ud;
                float s = den > 1e-12 ? saturate((uw - ud * dw) / den) : 0;
                float3 q = i.a + u * s;
                float t = max(dot(q - eye, d), 0);
                float dist = length(eye + d * t - q);
                float px = pixelSize(t);
                float rEff = max(i.hw, px * _MinPixels * 0.5);
                float cover = saturate((rEff - dist) / px + 0.5);
                // lines thinner than the minimum fade with their true width
                cover *= saturate(i.hw / rEff * 1.5);
                clip(cover - 0.5);
                // depth: where the ray meets the capsule's surface (front side)
                float h = sqrt(saturate(1 - (dist * dist) / (rEff * rEff)));
                float th = max(t - h * rEff, 0.001);
                float4 cp = mul(UNITY_MATRIX_VP, float4(eye + d * th, 1));
                depth = cp.z / cp.w;
                #if !defined(UNITY_REVERSED_Z)
                // OpenGL / OpenGL ES (Quest, Android): clip z runs -1..1 but the depth written runs 0..1
                // (2026-12-03: without this every line would count as nearer than it is)
                depth = depth * 0.5 + 0.5;
                #endif
                float shade = lerp(lerp(1 - _Shade, 1, h), 1, i.glow);
                return half4(i.col * shade, cover);
            }
            ENDCG
        }
    }
    Fallback Off
}
