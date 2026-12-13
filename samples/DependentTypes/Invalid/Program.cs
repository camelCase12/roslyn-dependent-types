using Tensors;

var a = new Tensor<float, [2, 3]>();
var b = new Tensor<float, [4, 5]>();

_ = a * b;
_ = a.MatMul(b);
Tensor<float, [2, 3]> transposed = a.Transpose();
_ = a.Reshape<[2, 4]>();
_ = a.At<2, 0>();
Tensor<int, [2, 3]> missingElement = [1, 2, 3, 4, 5];
