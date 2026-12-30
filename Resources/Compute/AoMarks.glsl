#[vertex]
#version 450

void main()
{
    gl_Position = vec4(gl_VertexIndex == 1 ? 3.0 : -1.0, gl_VertexIndex == 2 ? 3.0 : -1.0, 0.0, 1.0);
}

#[fragment]
#version 450

// Replaces the depth of marked surfaces (stencil test, see SplatMarks) with the one of the sky. For unity they don't exist yet
layout(location = 0) out float result;

void main()
{
    result = 0.0;
}
