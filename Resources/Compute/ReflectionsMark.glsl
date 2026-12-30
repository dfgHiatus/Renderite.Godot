#[vertex]
#version 450

// Copies the marks of SplatMarks.cs from the stencil buffer to a texture that compute shaders can read
void main()
{
    gl_Position = vec4(gl_VertexIndex == 1 ? 3.0 : -1.0, gl_VertexIndex == 2 ? 3.0 : -1.0, 0.0, 1.0);
}

#[fragment]
#version 450

layout(location = 0) out float marked;

void main()
{
    marked = 1.0;
}
